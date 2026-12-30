using System.ComponentModel;
using System.Diagnostics;
using PCL.Core.Utils.OS;
using PCL.Core.App.Localization;

namespace PCL;

internal static class BedrockWindowMonitor
{
    internal static async Task<bool> WaitAsync(Process? process, Action<int> reportSeconds,
        Action<bool, string, string> endLaunchProgress, string instancePath, IReadOnlySet<int>? existing = null,
        string? appId = null, string? targetDirectory = null, Action<Process>? onVisible = null)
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
                var candidate = FindGameProcess(targetDirectory, appId, existing!, out var visible);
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
                    if (process is null)
                    {
                        observed.Dispose();
                        observed = null;
                        return BedrockGameWindow.State.WaitingForProcess;
                    }
                    try
                    {
                        exitCode = observed.ExitCode;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or UnauthorizedAccessException)
                    {
                        ModBase.Log(ex, "[Bedrock] 无法读取游戏进程退出码", ModBase.LogLevel.Debug);
                    }
                    return BedrockGameWindow.State.Exited;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or UnauthorizedAccessException)
            {
                // 受保护的游戏进程可能不允许查询退出码，仍能通过 PID 识别窗口。
                if (!warned) ModBase.Log(ex, "[Bedrock] 无法查询游戏进程状态", ModBase.LogLevel.Debug);
                warned = true;
            }

            return process is not null && BedrockGameWindow.Inspect(process.Id) != BedrockGameWindow.WindowState.Hidden
                ? BedrockGameWindow.State.Visible
                : BedrockGameWindow.State.WaitingForWindow;
        }

        try
        {
            var result = await BedrockGameWindow.WaitAsync(Probe, reportSeconds, () => watch.Elapsed, Task.Delay);
            ModBase.Log($"[Bedrock] 窗口检测：{result}，PID={observed?.Id}，耗时 {watch.ElapsedMilliseconds} ms", ModBase.LogLevel.Normal);
            switch (result)
            {
                case BedrockGameWindow.State.Visible:
                    if (observed != null) onVisible?.Invoke(observed);
                    return true;
                case BedrockGameWindow.State.Exited:
                    throw new InvalidOperationException(Lang.Text("Bedrock.Launch.Exited", exitCode?.ToString() ?? Lang.Text("Common.State.Placeholder")));
                case BedrockGameWindow.State.NotStarted:
                    throw new InvalidOperationException(Lang.Text("Bedrock.Launch.NotStarted"));
                default:
                    if (observed != null) BedrockLaunchGuard.Remember(instancePath, observed.Id);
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

    internal static IDisposable? TryReserve(string instancePath)
    {
        var reservation = BedrockLaunchGuard.TryReserve(instancePath, out var pid);
        if (reservation is not null) return reservation;
        var message = pid.HasValue
            ? Lang.Text("Bedrock.Launch.StillRunning", pid.Value)
            : Lang.Text("Bedrock.Launch.AlreadyStarting");
        ModBase.Log("[Bedrock] " + message, ModBase.LogLevel.Hint, userSummary: message);
        return null;
    }

    private static IEnumerable<Process> EnumerateGameProcesses()
    {
        foreach (var name in ProcessNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or UnauthorizedAccessException)
            {
                ModBase.Log(ex, "[Bedrock] 无法枚举游戏进程", ModBase.LogLevel.Debug);
                continue;
            }
            foreach (var process in processes) yield return process;
        }
    }

    internal static HashSet<int> CaptureGameProcesses()
    {
        var ids = new HashSet<int>();
        foreach (var process in EnumerateGameProcesses())
        {
            using (process)
            {
                try
                {
                    ids.Add(process.Id);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or UnauthorizedAccessException)
                {
                    ModBase.Log(ex, "[Bedrock] 无法读取激活前的游戏进程 ID", ModBase.LogLevel.Debug);
                }
            }
        }
        return ids;
    }

    private static Process? FindGameProcess(string? directory, string? appId, IReadOnlySet<int> existing, out bool visible)
    {
        Process? best = null;
        var priority = 0;
        visible = false;
        foreach (var process in EnumerateGameProcesses())
        {
            try
            {
                string? path = null;
                if (directory != null)
                {
                    try
                    {
                        path = process.MainModule?.FileName;
                    }
                    catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or InvalidOperationException)
                    {
                        // 非常规权限的商店包仍可通过应用标识进行匹配。
                    }
                }
                var pid = process.Id;
                var actualAppId = string.IsNullOrEmpty(path) && !string.IsNullOrWhiteSpace(appId)
                    ? BedrockGameWindow.ApplicationId(pid)
                    : null;
                var window = BedrockGameWindow.Inspect(pid);
                var rank = BedrockGameWindow.MatchPriority(directory, path, existing.Contains(pid), window, appId, actualAppId);
                if (rank <= priority) continue;
                best?.Dispose();
                best = process;
                priority = rank;
                visible = window != BedrockGameWindow.WindowState.Hidden;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or UnauthorizedAccessException)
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
