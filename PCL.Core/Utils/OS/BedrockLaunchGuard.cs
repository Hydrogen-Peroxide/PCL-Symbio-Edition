using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace PCL.Core.Utils.OS;

// 两套界面可能在超时后互相切换，不能各自维护一份等待记录。
public static class BedrockLaunchGuard
{
    private static readonly Dictionary<string, (int Pid, DateTime Observed)> Pending = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> Starting = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Reservation(string key) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            lock (Pending)
            {
                if (_released) return;
                _released = true;
                Starting.Remove(key);
            }
        }
    }

    // 两个界面分别加载了启动模块，检查超时 PID 和占用启动名额必须在共享锁内一次完成。
    public static IDisposable? TryReserve(string directory, out int? runningPid)
    {
        var key = Key(directory);
        lock (Pending)
        {
            runningPid = GetRunning(key);
            return runningPid is null && Starting.Add(key) ? new Reservation(key) : null;
        }
    }

    private static string Key(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    public static void Remember(string directory, int pid)
    {
        lock (Pending)
        {
            Pending[Key(directory)] = (pid, DateTime.UtcNow);
        }
    }

    public static int? GetRunning(string directory) => GetRunning(directory, IsRunning);

    internal static int? GetRunning(string directory, Func<int, DateTime, bool> running)
    {
        var key = Key(directory);
        lock (Pending)
        {
            if (!Pending.TryGetValue(key, out var entry)) return null;
            if (running(entry.Pid, entry.Observed)) return entry.Pid;
            Pending.Remove(key);
            return null;
        }
    }

    private static bool IsRunning(int pid, DateTime observed)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            // 进程号可能已被系统分配给另一个程序。
            return !process.HasExited && process.StartTime.ToUniversalTime() <= observed;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException)
        {
            // 受保护的进程仍存在但查不到启动时间时，避免再次启动同一实例。
            return true;
        }
    }
}
