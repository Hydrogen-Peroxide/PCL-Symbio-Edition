using System;
using System.Threading;

namespace PCL.Core.Utils.OS;

// 两个界面共享系统包注册，旧操作未确认结束前不能再次部署或切换版本。
public sealed class BedrockDeploymentGuard : IDisposable
{
    private static readonly object Sync = new();
    private static BedrockDeploymentGuard? _active;
    private static long _generation;
    private static volatile bool _unconfirmed;
    private readonly Action<bool>? _onDelayed;

    private BedrockDeploymentGuard(Action<bool>? onDelayed)
    {
        _onDelayed = onDelayed;
    }

    public static bool IsBusy => _unconfirmed || Volatile.Read(ref _active) is not null;
    public static bool Unconfirmed => _unconfirmed;

    public static void MarkUnconfirmed()
    {
        // 回收 PowerShell 进程不代表系统已撤销部署，不能在同一会话内允许新的冲突操作。
        lock (Sync)
        {
            if (_active is not null) _unconfirmed = true;
        }
    }

    public static long Generation => Interlocked.Read(ref _generation);

    public static bool TrySnapshot(out long generation)
    {
        lock (Sync)
        {
            generation = _generation;
            return !_unconfirmed && _active is null;
        }
    }

    public static bool IsCurrent(long generation) =>
        TrySnapshot(out var current) && current == generation;

    public static BedrockDeploymentGuard? TryBegin(Action<bool>? onDelayed = null, long? expectedGeneration = null)
    {
        lock (Sync)
        {
            if (_unconfirmed || _active != null || expectedGeneration.HasValue && expectedGeneration.Value != _generation) return null;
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
