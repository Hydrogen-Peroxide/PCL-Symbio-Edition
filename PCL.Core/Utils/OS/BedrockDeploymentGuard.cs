using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace PCL.Core.Utils.OS;

public sealed partial class BedrockDeploymentGuard : IDisposable
{
    private static readonly object Sync = new();
    private static BedrockDeploymentGuard? _active;
    private static volatile bool _unconfirmed;
    internal static Func<Guid> ReadBootId { get; set; } = ReadWindowsBootId;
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
    public static bool BeginPackageChange()
    {
        lock (Sync)
        {
            if (_active is null) return true;
            return WritePending(_active._file);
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

    // 系统时间可能被手动调回，必须用启动标识判断是否重启。
    [StructLayout(LayoutKind.Sequential)]
    private struct BootEnvironment
    {
        public Guid Identifier;
        public uint FirmwareType;
        public ulong BootFlags;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(int informationClass, out BootEnvironment information,
        int length, out int returned);

    private static Guid ReadWindowsBootId()
    {
        const int SystemBootEnvironmentInformation = 90;
        if (!OperatingSystem.IsWindows()) return Guid.Empty;
        return NtQuerySystemInformation(SystemBootEnvironmentInformation, out var info, Marshal.SizeOf<BootEnvironment>(),
            out var length) == 0 && length >= 16 ? info.Identifier : Guid.Empty;
    }

    private static bool WritePending(FileStream file)
    {
        var boot = ReadBootId();
        if (boot == Guid.Empty) return false;
        file.Position = sizeof(long);
        file.Write(boot.ToByteArray());
        file.Flush(true);
        // 早期版本只检查读写独占句柄，依靠只读属性阻止它们覆盖未确认的部署记录。
        if (OperatingSystem.IsWindows())
            File.SetAttributes(file.SafeFileHandle, File.GetAttributes(file.SafeFileHandle) | FileAttributes.ReadOnly);
        return true;
    }

    private static void ClearPending(FileStream file)
    {
        if (OperatingSystem.IsWindows())
            File.SetAttributes(file.SafeFileHandle, File.GetAttributes(file.SafeFileHandle) & ~FileAttributes.ReadOnly);
        file.SetLength(sizeof(long));
        file.Flush(true);
    }

    private static bool HasRebooted(FileStream file)
    {
        var current = ReadBootId();
        if (current == Guid.Empty || file.Length != sizeof(long) + 16) return false;
        file.Position = sizeof(long);
        Span<byte> bytes = stackalloc byte[16];
        file.ReadExactly(bytes);
        var previous = new Guid(bytes);
        return previous != Guid.Empty && previous != current;
    }

    private static FileStream? TryOpen()
    {
        if (_active is not null || _unconfirmed) return null;
        FileStream? file = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
            if (OperatingSystem.IsWindows() && File.Exists(LockPath) &&
                (File.GetAttributes(LockPath) & FileAttributes.ReadOnly) != 0)
            {
                using var held = File.Open(LockPath, FileMode.Open, FileAccess.Read, FileShare.None);
                if (!HasRebooted(held))
                {
                    _unconfirmed = true;
                    return null;
                }
                // 确认重启以后才能解除旧程序的写保护。重新取得写句柄后还要再次核对文件内容。
                File.SetAttributes(LockPath, File.GetAttributes(held.SafeFileHandle) & ~FileAttributes.ReadOnly);
            }
            file = File.Open(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (file.Length > sizeof(long))
            {
                if (!HasRebooted(file))
                {
                    // 旧记录只有时间戳，无法可靠推断是否经历过重启。先以本次启动为界保留保护。
                    if (file.Length == 2 * sizeof(long) && ReadBootId() != Guid.Empty) WritePending(file);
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
