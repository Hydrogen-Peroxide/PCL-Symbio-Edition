using PCL.Core.App;

namespace PCL;

public static class ModVideoBack
{
    public static bool isMinimized = false; // 窗口是否被最小化

    /// <summary>
    ///     新 UI 的视频宿主桥接：shell 内的 MediaElement 由这些委托驱动，
    ///     使「游戏启动暂停」「最小化暂停」「强制播放」等行为对两种 UI 同时生效。
    /// </summary>
    public static Action? ShellPlay { get; set; }
    public static Action? ShellPause { get; set; }
    public static Action? ShellStop { get; set; }

    public static bool IsGaming // 判断用户是否在游戏中
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                GamingStateChanged?.Invoke(null, new BooleanEventArgs(value));
            }
        }
    }

    public static bool ForcePlay // 判断是否强行播放
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                ForcePlayChanged?.Invoke(null, new BooleanEventArgs(value));
            }
        }
    }

    public static event EventHandler<BooleanEventArgs>? GamingStateChanged;
    public static event EventHandler<BooleanEventArgs>? ForcePlayChanged;

    /// <summary>
    ///     尝试开始视频背景播放
    /// </summary>
    public static void VideoPlay()
    {
        ModBase.RunInUi(() =>
        {
            if (ModMain.frmMain.VideoBack.Source is not null && !isMinimized && !Config.Preference.LowUsageMode)
                if (!IsGaming || ForcePlay)
                    try
                    {
                        ModMain.frmMain.VideoBack.Play();
                        ShellPlay?.Invoke();
                        ModBase.Log("[UI] 已开始视频背景播放");
                    }
                    catch (Exception ex)
                    {
                        ModBase.Log(ex, "[UI] 开始视频背景播放失败");
                    }
        });
    }

    /// <summary>
    ///     尝试停止视频背景播放
    /// </summary>
    public static void VideoStop()
    {
        ModBase.RunInUi(() =>
        {
            try
            {
                ModMain.frmMain.VideoBack.Source = null;
                ModMain.frmMain.VideoBack.Stop();
                ModMain.frmMain.VideoBack.Position = TimeSpan.Zero;
                ShellStop?.Invoke();
                ModBase.Log("[UI] 已停止视频背景播放");
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[UI] 停止视频背景播放失败");
            }
        });
    }

    /// <summary>
    ///     尝试暂停视频背景播放
    /// </summary>
    public static void VideoPause()
    {
        // 窗口最小化后暂停
        // 游戏启动后暂停
        ModBase.RunInUi(() =>
        {
            if (isMinimized || Config.Preference.LowUsageMode)
            {
                if (ModMain.frmMain.VideoBack.Source is not null)
                    try
                    {
                        ModMain.frmMain.VideoBack.Pause();
                        ShellPause?.Invoke();
                        ModBase.Log("[UI] 已暂停视频背景播放");
                    }
                    catch (Exception ex)
                    {
                        ModBase.Log(ex, "[UI] 暂停视频背景播放失败");
                    }
            }
            else if (ForcePlay)
            {
            }
            else if (ModMain.frmMain.VideoBack.Source is not null)
            {
                try
                {
                    ModMain.frmMain.VideoBack.Pause();
                    ShellPause?.Invoke();
                    ModBase.Log("[UI] 已暂停视频背景播放");
                }
                catch (Exception ex)
                {
                    ModBase.Log(ex, "[UI] 暂停视频背景播放失败");
                }
            }
        });
    }

    public class BooleanEventArgs : EventArgs
    {
        public BooleanEventArgs(bool value)
        {
            Value = value;
        }

        public bool Value { get; set; }
    }
}
