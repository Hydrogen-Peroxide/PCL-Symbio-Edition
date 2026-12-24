using System.Windows;

namespace PCL;

/// <summary>
/// 为新版壳层提供旧界面窗口，避免启动第二个启动器进程。
/// </summary>
public static class LegacyShellHost
{
    private static Action<int>? requestSwitch;

    internal static Func<bool, (FrameworkElement View, Action<bool> SelectEdition)> CreateLobby { get; private set; } = null!;

    public static Window CreateWindow(Action<int> switchRequested,
        Func<bool, (FrameworkElement View, Action<bool> SelectEdition)> createLobby, bool isStartup,
        Action<Window> showWindow)
    {
        requestSwitch = switchRequested;
        CreateLobby = createLobby;
        // 只有冷启动的入场动画会延迟释放动画锁。
        ModAnimation.AniBeginControl();
        try
        {
            var window = new FormMain();
            if (!isStartup)
            {
                // 手动切换时第一帧就要与来源窗口重合，不能先显示启动动画的初始位置。
                window.TransformPos.Y = 0;
                window.TransformRotate.Angle = 0;
                window.Topmost = false;
            }
            showWindow(window);
            window.InitializeWindow(playStartupAnimation: isStartup);
            if (!isStartup) ModAnimation.AniEndControl();
            return window;
        }
        catch
        {
            ModAnimation.AniStop("Form Show");
            ModAnimation.AniEndControl();
            throw;
        }
    }

    public static bool IsWindowReady(Window window) => window is FormMain form && form.IsShellWindowReady;

    public static void CloseForSwitch(Window window)
    {
        if (window is FormMain form) form.CloseForShellSwitch();
    }

    public static bool RequestSwitch(int style)
    {
        if (requestSwitch is null) return false;
        requestSwitch(style);
        return true;
    }
}
