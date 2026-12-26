using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Utils.OS;

public sealed class BedrockDeploymentGuard : IDisposable
{
    private static readonly object Sync = new();
    private static BedrockDeploymentGuard? _active;
    private static volatile bool _unconfirmed;
    private static Task<long>? _bootTime;
    internal static Func<long> ReadBootTime { private get; set; } = ReadWindowsBootTime;
    private readonly FileStream _file;
    private readonly Action<bool>? _onDelayed;

    // 安装包由同一 Windows 用户的所有启动器共用，锁不能随实例目录或界面变化。
    internal static string LockPath { private get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCLSE", "bedrock-deployment.lock");

    private BedrockDeploymentGuard(FileStream file, long generation, Action<bool>? onDelayed)
    {
        _file = file;
        Generation = generation;
        _onDelayed = onDelayed;
    }

    public long Generation { get; }
    public static bool IsBusy => !TrySnapshot(out _);
    public static bool Unconfirmed => _unconfirmed;

    // 进程异常退出也会释放独占句柄。调用系统之前先落盘，避免另一个启动器误认为部署已结束。
    public static void BeginPackageChange()
    {
        lock (Sync)
        {
            if (_active is null) return;
            var file = _active._file;
            file.Position = sizeof(long);
            file.Write(BitConverter.GetBytes(DateTime.UtcNow.Ticks));
            file.Flush(true);
        }
    }

    public static void EndPackageChange()
    {
        lock (Sync)
        {
            if (_active is null || _unconfirmed) return;
            ClearPending(_active._file);
        }
    }

    public static void MarkUnconfirmed()
    {
        lock (Sync)
        {
            if (_active is not null) _unconfirmed = true;
        }
    }

    private static void ClearPending(FileStream file)
    {
        file.SetLength(sizeof(long));
        file.Flush(true);
    }

    private static long ReadWindowsBootTime()
    {
#if WINDOWS
        try
        {
            using var query = new System.Management.ManagementObjectSearcher(
                "SELECT LastBootUpTime FROM Win32_OperatingSystem");
            using var results = query.Get();
            foreach (System.Management.ManagementObject item in results)
            {
                if (item["LastBootUpTime"] is string boot)
                    return System.Management.ManagementDateTimeConverter.ToDateTime(boot).ToUniversalTime().Ticks;
            }
        }
        catch (Exception)
        {
            // 无法确认 Windows 已重新启动时保留保护，不能凭文件年龄推断部署已经结束。
        }
#endif
        return 0;
    }

    private static FileStream? TryOpen()
    {
        if (_active is not null || _unconfirmed) return null;
        FileStream? file = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
            file = File.Open(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (file.Length > sizeof(long))
            {
                // 仅在发现上一次异常退出的记录时查询启动时间。WMI 查询不能阻塞 UI。
                _bootTime ??= Task.Run(ReadBootTime);
                if (!_bootTime.IsCompletedSuccessfully) return null;
                file.Position = sizeof(long);
                Span<byte> bytes = stackalloc byte[sizeof(long)];
                if (file.Length != 2 * sizeof(long) || file.Read(bytes) != bytes.Length ||
                    _bootTime.Result <= BitConverter.ToInt64(bytes))
                {
                    _unconfirmed = true;
                    return null;
                }
                ClearPending(file);
            }
            file.Position = 0;
            var opened = file;
            file = null;
            return opened;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            file?.Dispose();
        }
    }

    private static long ReadGeneration(FileStream file)
    {
        if (file.Length != sizeof(long)) return 0;
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        file.ReadExactly(bytes);
        return BitConverter.ToInt64(bytes);
    }

    public static bool TrySnapshot(out long generation)
    {
        lock (Sync)
        {
            using var file = TryOpen();
            generation = 0;
            if (file is null) return false;
            try
            {
                generation = ReadGeneration(file);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    public static bool IsCurrent(long generation) =>
        TrySnapshot(out var current) && current == generation;

    public static BedrockDeploymentGuard? TryBegin(Action<bool>? onDelayed = null, long? expectedGeneration = null)
    {
        lock (Sync)
        {
            var file = TryOpen();
            if (file is null) return null;
            try
            {
                var previous = ReadGeneration(file);
                if (expectedGeneration is { } expected && expected != previous) return null;

                // 另一进程也可能在检测与 UI 回调之间完成切换，序号必须与锁一起共享。
                var generation = unchecked(previous + 1);
                file.Position = 0;
                file.Write(BitConverter.GetBytes(generation));
                file.Flush();
                var guard = new BedrockDeploymentGuard(file, generation, onDelayed);
                Volatile.Write(ref _active, guard);
                return guard;
            }
            finally
            {
                if (_active is null) file.Dispose();
            }
        }
    }

    public static void NotifyDelayed(bool dependency) => Volatile.Read(ref _active)?._onDelayed?.Invoke(dependency);

    public void Dispose()
    {
        lock (Sync)
        {
            if (!ReferenceEquals(_active, this)) return;
            Volatile.Write(ref _active, null);
            _file.Dispose();
        }
    }
}
