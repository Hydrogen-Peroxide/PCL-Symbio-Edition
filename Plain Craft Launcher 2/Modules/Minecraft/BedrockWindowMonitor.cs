using System.Diagnostics;
using PCL.Core.App.Localization;

namespace PCL;

internal static class BedrockWindowMonitor
{
    internal static async Task<bool> WaitAsync(Process? process, Action<int> reportSeconds,
        Action<bool, string, string> endLaunchProgress, string? directory = null, IReadOnlySet<int>? existing = null)
    {
        if (process is null) ArgumentNullException.ThrowIfNull(existing);
        var watch = Stopwatch.StartNew();
        var observed = process;
        int? exitCode = null;
        var warned = false;

        BedrockGameWindow.State Probe()
        {
            if (process is null)
            {
                // 同名进程可能先起辅助实例再出主窗口，不把第一次枚举到的进程固定为唯一目标。
                var candidate = FindGameProcess(directory, existing!, out var visible);
                if (candidate is not null)
                {
                    observed?.Dispose();
                    observed = candidate;
                    if (visible) return BedrockGameWindow.State.Visible;
                }
            }
            if (observed is null) return BedrockGameWindow.State.WaitingForProcess;
            try
            {
                if (observed.HasExited)
                {
                    try { exitCode = observed.ExitCode; }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        ModBase.Log(ex, "[Bedrock] 无法读取游戏进程退出码", ModBase.LogLevel.Debug);
                    }
                    return BedrockGameWindow.State.Exited;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // 受保护的游戏进程可能不允许查询退出码，仍能通过 PID 识别窗口。
                if (!warned) ModBase.Log(ex, "[Bedrock] 无法查询游戏进程状态", ModBase.LogLevel.Debug);
                warned = true;
            }

            return process is not null && BedrockGameWindow.Inspect(process.Id, false) != BedrockGameWindow.WindowState.Hidden
                ? BedrockGameWindow.State.Visible
                : BedrockGameWindow.State.WaitingForWindow;
        }

        try
        {
            var result = await BedrockGameWindow.WaitAsync(Probe, reportSeconds, () => watch.Elapsed, Task.Delay);
            ModBase.Log($"[Bedrock] 窗口检测：{result}，PID={observed?.Id}，耗时 {watch.ElapsedMilliseconds} ms");
            switch (result)
            {
                case BedrockGameWindow.State.Visible:
                    return true;
                case BedrockGameWindow.State.Exited:
                    throw new InvalidOperationException(Lang.Text("Bedrock.Launch.Exited", exitCode?.ToString() ?? "—"));
                case BedrockGameWindow.State.NotStarted:
                    throw new InvalidOperationException(Lang.Text("Bedrock.Launch.NotStarted"));
                default:
                    var detail = Lang.Text("Bedrock.Launch.WindowTimeout", observed?.Id);
                    ModBase.Log("[Bedrock] " + detail, ModBase.LogLevel.Hint, userSummary: detail);
                    endLaunchProgress(false, Lang.Text("Bedrock.Launch.WindowUnconfirmed"), detail);
                    return false;
            }
        }
        finally
        {
            if (process is null) observed?.Dispose();
        }
    }

    private static readonly string[] ProcessNames = ["Minecraft.Windows", "Minecraft.Win10.DX11"];

    internal static HashSet<int> CaptureGameProcesses()
    {
        var ids = new HashSet<int>();
        foreach (var name in ProcessNames)
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process) ids.Add(process.Id);
        }
        return ids;
    }

    private static Process? FindGameProcess(string? directory, IReadOnlySet<int> existing, out bool visible)
    {
        Process? best = null;
        var priority = 0;
        visible = false;
        foreach (var name in ProcessNames)
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (process.HasExited) continue;
                string? path = null;
                try { path = process.MainModule?.FileName; }
                catch (System.ComponentModel.Win32Exception) { /* 部分商店包不允许读取主模块。 */ }
                var window = BedrockGameWindow.Inspect(process.Id, true);
                var rank = BedrockGameWindow.MatchPriority(directory, path, existing.Contains(process.Id), window);
                if (rank <= priority) continue;
                best?.Dispose();
                best = process;
                priority = rank;
                visible = window != BedrockGameWindow.WindowState.Hidden;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // 枚举时游戏可能刚好退出，下一轮会同时核对上次观察的进程。
            }
            finally
            {
                if (!ReferenceEquals(best, process)) process.Dispose();
            }
        }
        return best;
    }
}
