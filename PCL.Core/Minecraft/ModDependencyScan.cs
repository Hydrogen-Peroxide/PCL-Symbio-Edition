using System;
using System.Threading;

namespace PCL.Core.Minecraft;

public sealed class ModDependencyScan(Action schedule)
{
    private Action? _schedule = schedule;

    // 列表加载完成和打开关系页可能同时触发，只有首次请求需要启动后台任务。
    public void Start(bool enabled = true)
    {
        if (enabled) Interlocked.Exchange(ref _schedule, null)?.Invoke();
    }
}
