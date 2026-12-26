using System.IO;
using Microsoft.Win32.SafeHandles;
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
        var lastSeen = TimeSpan.Zero;
        while (true)
        {
            var state = probe();
            if (state is State.Visible or State.Exited) return state;

            var duration = elapsed();
            // 激活过程中辅助进程可能先退出，给真正的游戏进程留出接替时间，但不延长总等待上限。
            if (state == State.WaitingForWindow) lastSeen = duration;
            if (state == State.WaitingForProcess &&
                (duration - lastSeen >= TimeSpan.FromSeconds(20) || duration >= TimeSpan.FromSeconds(60)))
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

    internal static int MatchPriority(string? directory, string? executable, bool existing, WindowState window,
        string? expectedAppId = null, string? actualAppId = null)
    {
        // 进程名、前台状态和启动时间都不能单独证明窗口属于所选实例。
        if (!string.IsNullOrEmpty(directory) && !string.IsNullOrEmpty(executable))
        {
            var root = Path.GetFullPath(directory);
            if (!Path.EndsInDirectorySeparator(root)) root += Path.DirectorySeparatorChar;
            if (!executable.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return 0;
        }
        else if (string.IsNullOrWhiteSpace(expectedAppId) ||
                 !string.Equals(expectedAppId, actualAppId, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (existing && window == WindowState.Hidden) return 0;
        return (existing ? 10 : 20) + (int)window;
    }

    internal static string? ApplicationId(int pid)
    {
        // 商店应用可能不允许枚举模块，只申请查询应用标识所需的最低权限。
        const uint QueryLimitedInformation = 0x1000;
        using var handle = OpenProcess(QueryLimitedInformation, false, pid);
        if (handle.IsInvalid) return null;
        uint length = 0;
        const int InsufficientBuffer = 122;
        if (GetApplicationUserModelId(handle, ref length, null) != InsufficientBuffer || length is 0 or > 1024)
            return null;
        var buffer = new StringBuilder((int)length);
        return GetApplicationUserModelId(handle, ref length, buffer) == 0 ? buffer.ToString() : null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle handle, ref uint length, StringBuilder? appId);

    internal static WindowState Inspect(int processId)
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
