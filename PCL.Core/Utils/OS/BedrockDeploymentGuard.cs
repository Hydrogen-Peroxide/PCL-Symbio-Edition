using System;
using System.Threading;

namespace PCL.Core.Utils.OS;

// 系统包注册由两个界面共用。等待超时只结束前台等待，后台操作退出前不能再切版本。
public sealed class BedrockDeploymentGuard : IDisposable
{
    private static BedrockDeploymentGuard? _active;

    private BedrockDeploymentGuard() { }

    public static bool IsBusy => Volatile.Read(ref _active) is not null;

    public static BedrockDeploymentGuard? TryBegin()
    {
        var guard = new BedrockDeploymentGuard();
        return Interlocked.CompareExchange(ref _active, guard, null) is null ? guard : null;
    }

    public void Dispose() => Interlocked.CompareExchange(ref _active, null, this);
}
