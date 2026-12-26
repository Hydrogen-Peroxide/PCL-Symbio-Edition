using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using PCL.Core.App.Localization;

namespace PCL.Core.Utils.OS;

public sealed partial class BedrockDeploymentGuard : IDisposable
{
    private static readonly object Sync = new();
    private static BedrockDeploymentGuard? _active;
    private static volatile bool _unconfirmed;
    private static volatile bool _bootIdUnavailable;
    internal static Action<FileStream, bool> SetProtection { get; set; } = SetFileProtection;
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
    public static bool BootIdUnavailable => _bootIdUnavailable;

    // 保留早期启动器已编译的 void 签名。
    public static void BeginPackageChange()
    {
        if (!TryBeginPackageChange()) throw new InvalidOperationException(Lang.Text("Bedrock.Install.BootIdUnavailable"));
    }

    public static bool TryBeginPackageChange()
    {
        lock (Sync)
        {
            if (_active is null) return true;
            try
            {
                return WritePending(_active._file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 还没有创建 PowerShell，不能把写保护失败当成仍在部署。
                TryClearPending(_active._file);
                throw;
            }
        }
    }

    public static void EndPackageChange()
    {
        lock (Sync)
        {
            if (_active is null || _unconfirmed) return;
            TryClearPending(_active._file);
        }
    }

    private static void TryClearPending(FileStream file)
    {
        try
        {
            ClearPending(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不能遮盖命令的真实结果，更不能因此触发卸载重试。
            System.Diagnostics.Trace.TraceWarning($"[Bedrock] 清理部署记录失败：{ex.Message}");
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
        try
        {
            return NtQuerySystemInformation(SystemBootEnvironmentInformation, out var info, Marshal.SizeOf<BootEnvironment>(),
                out var length) == 0 && length >= 16 ? info.Identifier : Guid.Empty;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return Guid.Empty;
        }
    }

    private static Guid GetBootId()
    {
        var boot = ReadBootId();
        _bootIdUnavailable = boot == Guid.Empty;
        return boot;
    }

    private static bool WritePending(FileStream file)
    {
        var boot = GetBootId();
        if (boot == Guid.Empty) return false;
        file.Position = sizeof(long);
        file.Write(boot.ToByteArray());
        file.Flush(true);
        // 早期版本只检查读写独占句柄，依靠只读属性阻止它们覆盖未确认的部署记录。
        SetProtection(file, true);
        return true;
    }

    private static void SetFileProtection(FileStream file, bool protect)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (protect)
        {
            File.SetAttributes(file.SafeFileHandle, File.GetAttributes(file.SafeFileHandle) | FileAttributes.ReadOnly);
        }
        else
        {
            // 恢复时持有的只读句柄没有写属性权限，保持独占并通过路径解除保护。
            File.SetAttributes(LockPath, File.GetAttributes(LockPath) & ~FileAttributes.ReadOnly);
        }
    }

    private static void ClearPending(FileStream file)
    {
        // 先删除已完成的记录；即使解除只读失败，下一次打开也能识别并恢复。
        file.SetLength(sizeof(long));
        file.Flush(true);
        SetProtection(file, false);
    }

    private static bool HasRebooted(FileStream file)
    {
        var current = GetBootId();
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
                if (held.Length != sizeof(long) && !HasRebooted(held))
                {
                    _unconfirmed = !_bootIdUnavailable;
                    return null;
                }
                SetProtection(held, false);
            }
            file = File.Open(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (file.Length > sizeof(long))
            {
                if (!HasRebooted(file))
                {
                    // 旧记录只有时间戳，无法可靠推断是否经历过重启。先以本次启动为界保留保护。
                    if (file.Length == 2 * sizeof(long) && !_bootIdUnavailable) WritePending(file);
                    _unconfirmed = !_bootIdUnavailable;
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
