using System;
using System.IO;
using System.Threading;

namespace PCL.Core.Utils.OS;

public sealed class BedrockDeploymentGuard : IDisposable
{
    private static readonly object Sync = new();
    private static BedrockDeploymentGuard? _active;
    private static FileStream? _unconfirmed;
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
    public static bool Unconfirmed => Volatile.Read(ref _unconfirmed) is not null;

    public static void MarkUnconfirmed()
    {
        // PowerShell 被回收不代表 Windows 已撤销部署。保留文件句柄，防止其他进程在此期间重试。
        lock (Sync)
        {
            if (_active is not null) Volatile.Write(ref _unconfirmed, _active._file);
        }
    }

    private static FileStream? TryOpen()
    {
        if (_active is not null || _unconfirmed is not null) return null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
            // 文件句柄可跨异步线程释放，进程异常退出时也会由系统回收。
            return File.Open(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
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
            if (_unconfirmed is null) _file.Dispose();
        }
    }
}
