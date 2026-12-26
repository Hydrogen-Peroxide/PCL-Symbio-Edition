using System;
using System.Threading;

namespace PCL.Core.Utils.OS;

// 系统包注册由两个界面共用。等待超时只结束前台等待，后台操作退出前不能再切版本。
public sealed class BedrockDeploymentGuard : IDisposable
{
    private static readonly object Sync = new();
    private static BedrockDeploymentGuard? _active;
    private static long _generation;
    private readonly Action<bool>? _onDelayed;

    private BedrockDeploymentGuard(Action<bool>? onDelayed)
    {
        _onDelayed = onDelayed;
    }

    public static bool IsBusy => Volatile.Read(ref _active) is not null;
    public static long Generation => Interlocked.Read(ref _generation);

    public static BedrockDeploymentGuard? TryBegin(Action<bool>? onDelayed = null, long? expectedGeneration = null)
    {
        lock (Sync)
        {
            if (_active != null || expectedGeneration.HasValue && expectedGeneration.Value != _generation) return null;
            var guard = new BedrockDeploymentGuard(onDelayed);
            Volatile.Write(ref _active, guard);
            // 即使操作在扫描回调前已完成，操作开始前的检测结果也不能再应用。
            Interlocked.Increment(ref _generation);
            return guard;
        }
    }

    public static void NotifyDelayed(bool dependency) => Volatile.Read(ref _active)?._onDelayed?.Invoke(dependency);

    public void Dispose()
    {
        lock (Sync)
        {
            if (ReferenceEquals(_active, this)) Volatile.Write(ref _active, null);
        }
    }
}
