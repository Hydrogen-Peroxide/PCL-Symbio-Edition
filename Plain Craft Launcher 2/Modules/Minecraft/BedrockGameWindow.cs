using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PCL;

internal static class BedrockGameWindow
{
    internal enum State { WaitingForProcess, WaitingForWindow, Visible, Exited, NotStarted, TimedOut }

    // 进程启动和窗口出现是不同阶段。慢启动只结束前台等待，由退出监视继续持有隔离租约。
    internal static async Task<State> WaitAsync(Func<State> probe, Action<int> reportSeconds,
        Func<TimeSpan> elapsed, Func<int, Task> delay)
    {
        var lastReport = 0;
        while (true)
        {
            var state = probe();
            if (state is State.Visible or State.Exited) return state;

            var duration = elapsed();
            if (state == State.WaitingForProcess && duration >= TimeSpan.FromSeconds(20))
                return State.NotStarted;
            if (duration >= TimeSpan.FromSeconds(60)) return State.TimedOut;

            var seconds = (int)duration.TotalSeconds;
            if (seconds != lastReport)
            {
                reportSeconds(seconds);
                lastReport = seconds;
            }

            // 仅在最初几秒保持较快响应，慢启动时降低桌面窗口枚举频率。
            await delay(seconds < 5 ? 200 : 500).ConfigureAwait(false);
        }
    }

    internal enum WindowState { Hidden, Visible, Foreground }

    internal static int MatchPriority(string? directory, string? executable, bool existing, WindowState window)
    {
        // 已有 UWP 实例可以被重新激活。路径不可读时，不能把其他实例原本就存在的窗口判为本次成功。
        var verified = false;
        if (!string.IsNullOrEmpty(directory) && !string.IsNullOrEmpty(executable))
        {
            var root = Path.GetFullPath(directory);
            if (!Path.EndsInDirectorySeparator(root)) root += Path.DirectorySeparatorChar;
            if (!executable.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return 0;
            verified = true;
        }
        if (existing && !verified && window != WindowState.Foreground) return 0;
        if (existing && window == WindowState.Hidden) return 0;

        // 同目录有新进程时，不能用已有窗口提前报成功。无路径时优先信任重新获得前台的窗口。
        if (verified) return (existing ? 10 : 20) + (int)window;
        return 1 + (int)window * 2 + (existing ? 0 : 1);
    }

    internal static WindowState Inspect(int processId, bool allowUwpHost)
    {
        var found = false;
        var foreground = GetForegroundWindow();
        StringBuilder? className = null;

        bool BelongsToGame(IntPtr window)
        {
            GetWindowThreadProcessId(window, out var owner);
            return owner == processId;
        }

        // 先按 PID 判断，避免对每个窗口跨线程读取标题，兼容空标题、非英文标题及多实例。
        bool Matches(IntPtr window)
        {
            if (!IsWindowVisible(window)) return false;
            if (BelongsToGame(window)) return true;
            // UWP 的顶层窗口可能属于 ApplicationFrameHost，子窗口才属于本次游戏进程。
            if (!allowUwpHost) return false;
            className ??= new StringBuilder(64);
            if (GetClassName(window, className, className.Capacity) == 0 ||
                !className.Equals("ApplicationFrameWindow".AsSpan())) return false;
            var childFound = false;
            EnumChildWindows(window, (child, _) =>
            {
                childFound = BelongsToGame(child);
                return !childFound;
            }, IntPtr.Zero);
            return childFound;
        }

        if (foreground != IntPtr.Zero && Matches(foreground)) return WindowState.Foreground;
        EnumWindows((window, _) =>
        {
            found = Matches(window);
            return !found;
        }, IntPtr.Zero);
        return found ? WindowState.Visible : WindowState.Hidden;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc visitor, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc visitor, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder buffer, int capacity);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
