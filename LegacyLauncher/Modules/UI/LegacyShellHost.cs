using System.Windows;

namespace PCL;

/// <summary>
/// 为新版壳层提供旧界面窗口，避免启动第二个启动器进程。
/// </summary>
public static class LegacyShellHost
{
    private static Action<int>? requestSwitch;

    internal static Func<bool, FrameworkElement> CreateLobby { get; private set; } = null!;

    public static Window CreateWindow(Action<int> switchRequested, Func<bool, FrameworkElement> createLobby)
    {
        requestSwitch = switchRequested;
        CreateLobby = createLobby;
        // 内嵌旧界面会跳过旧 Application 的启动事件，入场动画仍需配对释放一次。
        ModAnimation.AniBeginControl();
        try
        {
            var window = new FormMain();
            window.Show();
            window.InitializeForShellSwitch();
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
