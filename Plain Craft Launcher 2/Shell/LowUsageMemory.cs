using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace PCL;

internal sealed class LowUsageMemory
{
    private readonly Window _window;
    private readonly DispatcherTimer _idle;
    private bool _enabled;
    private bool _heapCollected;
    private long _lastBackgroundTrim;
    internal volatile bool Background;

    internal LowUsageMemory(Window window)
    {
        _window = window;
        _idle = new DispatcherTimer(DispatcherPriority.ApplicationIdle, window.Dispatcher);
        _idle.Tick += TrimOnce;
        window.Activated += (_, _) => UpdateState();
        window.Deactivated += (_, _) => UpdateState();
        window.IsVisibleChanged += (_, _) => UpdateState();
        window.StateChanged += (_, _) => UpdateState();
        window.Closed += (_, _) => SetEnabled(false);
    }

    internal void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        UpdateState();
    }

    private void UpdateState()
    {
        _idle.Stop();
        _heapCollected = false;
        Background = false;
        if (!_enabled || (_window.IsVisible && _window.IsActive && _window.WindowState != WindowState.Minimized)) return;

        // 短暂切换窗口或打开对话框时，避免立即触发堆压缩和重新调页。
        _idle.Interval = TimeSpan.FromSeconds(3);
        _idle.Start();
    }

    private void TrimOnce(object? sender, EventArgs e)
    {
        if (AccountSignIn.IsActive || ModLaunch.mcLoginLoader.State == ModBase.LoadState.Loading ||
            ModLaunch.mcLaunchLoader.State == ModBase.LoadState.Loading || DownloadTasks.GetActive().Length != 0)
            return;

        Background = true;
        if (!_heapCollected)
        {
            long now = Environment.TickCount64;
            if (_lastBackgroundTrim != 0 && now - _lastBackgroundTrim < 30000)
            {
                _idle.Stop();
                return;
            }

            // 先让终结器和 WPF 渲染线程释放资源，下一次空闲再整理工作集。
            _lastBackgroundTrim = now;
            _heapCollected = true;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            return;
        }

        _idle.Stop();
        if (!K32EmptyWorkingSet(new IntPtr(-1)))
            ModBase.Log($"[Memory] 回收工作集失败，错误码 {Marshal.GetLastWin32Error()}", ModBase.LogLevel.Debug);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32EmptyWorkingSet(IntPtr process);
}
