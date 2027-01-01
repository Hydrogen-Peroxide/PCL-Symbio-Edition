using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using PeNet;

namespace PCL;

/// <summary>
///     基岩版 GDK 便携版的 DLL 模组支持。
///     GDK 便携版的主程序是磁盘上的普通文件，不受 UWP 的代码完整性限制，因此可以改它的导入表。
///     流程：把要加载的 DLL 放到 exe 同目录 → 用 PE 静态导入写进 Minecraft.Windows.exe →
///     挂起创建进程（BLoader 的 DllMain 在加载器初始化阶段执行，XUser 管道要先就绪）→ 恢复主线程。
///     静态导入由系统加载器在 OEP 之前完成，LeviLamina 接管内存分配器时游戏还没开始分配，
///     这也是 BMCBL 的做法；远程线程晚注入会让游戏先用旧分配器再被接管，随后在 mi_free 里崩溃。
/// </summary>
public static class ModBedrockMods
{
    public const string ModsFolderName = "mods";

    /// <summary>与 BedrockBoot 同名的预加载目录：放这里的 DLL 不区分加载器，启动时一律静态导入。</summary>
    public const string PreloadFolderName = "preload";

    /// <summary>等待单个注入线程结束的上限。BLoader 首次初始化较慢，给足余量。</summary>
    private const uint InjectionTimeoutMs = 60000;

    public sealed class BedrockModInjectionException(string modPath, string message)
        : InvalidOperationException(message)
    {
        public string ModPath { get; } = modPath;
    }

    public static string GetModsDirectory(string gameDirectory)
    {
        return Path.Combine(gameDirectory, ModsFolderName);
    }

    public static string GetPreloadDirectory(string gameDirectory)
    {
        return Path.Combine(gameDirectory, PreloadFolderName);
    }

    /// <summary>preload 目录内的 DLL，不依赖加载器选择。</summary>
    public static string[] GetPreloadFiles(string gameDirectory)
    {
        try
        {
            var directory = GetPreloadDirectory(gameDirectory);
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                : [];
        }
        catch
        {
            return [];
        }
    }

    public static string[] GetModFiles(string gameDirectory)
    {
        try
        {
            var directory = GetModsDirectory(gameDirectory);
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                : [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>启动游戏，并在需要时把 DLL 模组写进 exe 导入表；找不到主程序以外的失败都会退化为普通启动。</summary>
    public static Process? Launch(string exePath, string workingDirectory, string? arguments,
        IReadOnlyList<string> mods, BLoaderXUserBridge.Session? xuserSession = null)
    {
        // 跨架构无法静态导入：ARM64 版启动器改不了 x64 游戏主程序
        if (xuserSession is not null && RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("基岩版 Xbox 登录需要 x64 启动器来部署 BLoader.dll。");
        if (xuserSession is not null && mods.Count == 0)
            throw new InvalidOperationException("基岩版登录会话缺少 BLoader.dll，游戏未启动。");

        if (mods.Count == 0 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            if (mods.Count > 0)
                ModBase.Log("[Bedrock] 当前启动器不是 x64 架构，已跳过 DLL 模组静态导入", ModBase.LogLevel.Hint,
                    userSummary: "当前架构不支持基岩版 DLL 模组加载，本次未加载模组");
            // 没有模组要加载时把 exe 还原成原版，否则它会继续导入已经不存在的 BLoader.dll
            TryRestoreExecutable(exePath);
            return StartDirect(exePath, workingDirectory, arguments);
        }

        try
        {
            return StartWithStaticImport(exePath, workingDirectory, arguments, mods, xuserSession);
        }
        catch (InjectionProcessTerminationException)
        {
            // 不能确认旧进程结束时禁止再启动一份。
            throw;
        }
        catch (Exception ex)
        {
            if (ex is BedrockModInjectionException injectionException)
                BedrockLaunchDiagnostics.RecordFailure(injectionException.ModPath, ex.Message);
            if (xuserSession is not null)
            {
                ModBase.Log(ex, "基岩版 Xbox 会话静态导入失败，已阻止无登录会话启动", ModBase.LogLevel.Hint,
                    userSummary: "基岩版登录会话准备失败，游戏未启动");
                throw new InvalidOperationException("基岩版 Xbox 登录会话准备失败，游戏未启动。", ex);
            }
            ModBase.Log(ex, $"静态导入基岩版 DLL 模组失败（{mods.Count} 个），本次直接启动", ModBase.LogLevel.Hint,
                userSummary: "加载基岩版 DLL 模组失败，本次未加载模组");
            return StartDirect(exePath, workingDirectory, arguments);
        }
    }

    /// <summary>
    ///     对已存在的 Minecraft 进程做延迟附加。
    ///     BLoader 的 DllMain 已按“进程主体开始运行后注入”设计，包激活先拿到包身份再注入，
    ///     可以同时保留 Xbox 会话与 FileOpenPicker 等系统功能。
    /// </summary>
    public static Process AttachToExistingProcess(Process process, IReadOnlyList<string> mods,
        BLoaderXUserBridge.Session? xuserSession = null)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("基岩版 DLL 附加需要 x64 启动器。");
        if (xuserSession is not null && mods.Count == 0)
            throw new InvalidOperationException("基岩版登录会话缺少 BLoader.dll。");

        try
        {
            if (xuserSession is not null)
                BLoaderXUserBridge.BeginForSuspendedProcess(process.Id, xuserSession);

            var remoteLoadLibrary = WaitForRemoteLoadLibrary(process.Id, 5000);
            if (remoteLoadLibrary == IntPtr.Zero)
                throw new InvalidOperationException("无法定位目标进程中的 LoadLibraryW。");

            foreach (var mod in mods)
                InjectModule(process.Handle, remoteLoadLibrary, mod);
        }
        catch (BedrockModInjectionException ex)
        {
            BedrockLaunchDiagnostics.RecordFailure(ex.ModPath, ex.Message);
            throw;
        }

        return process;
    }

    private static Process StartDirect(string exePath, string workingDirectory, string? arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false
        };
        if (!string.IsNullOrEmpty(arguments))
            startInfo.Arguments = arguments;

        return Process.Start(startInfo)!;
    }

    private static Process? StartWithStaticImport(string exePath, string workingDirectory, string? arguments,
        IReadOnlyList<string> mods, BLoaderXUserBridge.Session? xuserSession)
    {
        var exeDirectory = Path.GetDirectoryName(exePath) ?? workingDirectory;

        // 1. 把要加载的 DLL 放到 exe 同目录：导入表里写的是裸文件名，加载器只在应用目录里按名字找
        var imports = new List<ModBedrockPePatch.ImportEntry>(mods.Count);
        foreach (var mod in mods)
        {
            var fileName = Path.GetFileName(mod);
            var deployed = DeployMod(mod, exeDirectory);
            var function = ResolveImportFunction(deployed);
            if (function is null)
            {
                ModBase.Log($"[Bedrock] 模组没有具名导出，无法静态导入，已跳过: {fileName}", ModBase.LogLevel.Hint);
                continue;
            }
            imports.Add(new ModBedrockPePatch.ImportEntry(fileName, function));
        }

        if (imports.Count == 0)
        {
            TryRestoreExecutable(exePath);
            return StartDirect(exePath, workingDirectory, arguments);
        }

        // 2. 写进 exe 导入表；系统加载器会在 OEP 之前加载这些 DLL 并执行 DllMain
        ModBedrockPePatch.EnsurePatched(exePath, imports);
        ModBase.Log(
            $"[Bedrock] 已把 {imports.Count} 个 DLL 写入游戏主程序导入表: {string.Join(", ", imports.Select(import => import.Module))}",
            ModBase.LogLevel.Normal);

        // 3. 挂起创建：BLoader 的 DllMain 在加载器初始化阶段就执行，XUser 管道必须先于它建好
        var commandLine = new StringBuilder();
        commandLine.Append('"').Append(exePath).Append('"');
        if (!string.IsNullOrEmpty(arguments))
            commandLine.Append(' ').Append(arguments);

        var startupInfo = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        if (!CreateProcessW(exePath, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CreateSuspended | CreateUnicodeEnvironment, IntPtr.Zero, workingDirectory,
                ref startupInfo, out var processInfo))
            throw new InvalidOperationException($"创建游戏进程失败（错误码 {Marshal.GetLastWin32Error()}）");

        try
        {
            if (xuserSession is not null)
                BLoaderXUserBridge.BeginForSuspendedProcess((int)processInfo.dwProcessId, xuserSession);

            if (ResumeThread(processInfo.hThread) == uint.MaxValue)
                throw new InvalidOperationException($"恢复游戏主线程失败（错误码 {Marshal.GetLastWin32Error()}）");
        }
        catch
        {
            // 终止失败时禁止普通启动回退，避免遗留游戏进程与下一次启动并存。
            AbortCreatedProcess(processInfo.hProcess, WaitForSingleObject,
                handle => TerminateProcess(handle, 1));
            throw;
        }
        finally
        {
            CloseHandle(processInfo.hThread);
            CloseHandle(processInfo.hProcess);
        }

        try
        {
            return Process.GetProcessById((int)processInfo.dwProcessId);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把 DLL 复制到 exe 同目录（内容一致时跳过）；导入表按裸文件名解析，加载器只在应用目录里找。</summary>
    private static string DeployMod(string modPath, string exeDirectory)
    {
        var destination = Path.Combine(exeDirectory, Path.GetFileName(modPath));
        if (string.Equals(Path.GetFullPath(modPath), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            return destination;

        Directory.CreateDirectory(exeDirectory);
        if (File.Exists(destination) && FilesEqual(modPath, destination)) return destination;
        File.Copy(modPath, destination, true);
        return destination;
    }

    private static bool FilesEqual(string left, string right)
    {
        try
        {
            if (new FileInfo(left).Length != new FileInfo(right).Length) return false;
            using var leftStream = File.OpenRead(left);
            using var rightStream = File.OpenRead(right);
            return SHA256.HashData(leftStream).AsSpan().SequenceEqual(SHA256.HashData(rightStream));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     PE 静态导入必须指名一个导出函数（PeNet 只支持按名称导入）：优先 DllMain，
    ///     没有 DllMain 就用第一个具名导出；完全没有具名导出的 DLL 没法静态导入，返回 null。
    /// </summary>
    private static string? ResolveImportFunction(string dllPath)
    {
        try
        {
            using var stream = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var pe = new PeFile(stream);
            var names = pe.ExportedFunctions?
                .Where(function => !string.IsNullOrEmpty(function.Name))
                .Select(function => function.Name!)
                .ToList() ?? [];
            if (names.Count == 0) return null;
            return names.FirstOrDefault(name => string.Equals(name, "DllMain", StringComparison.OrdinalIgnoreCase))
                   ?? names[0];
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[Bedrock] 读取模组导出表失败: {Path.GetFileName(dllPath)}", ModBase.LogLevel.Hint);
            return null;
        }
    }

    /// <summary>把 exe 还原成没打导入补丁的原版；没打过补丁时什么也不做。</summary>
    private static void TryRestoreExecutable(string exePath)
    {
        try
        {
            if (!ModBedrockPePatch.IsPatched(exePath)) return;
            if (ModBedrockPePatch.Restore(exePath))
                ModBase.Log("[Bedrock] 已还原游戏主程序的 DLL 静态导入补丁", ModBase.LogLevel.Normal);
            else
                ModBase.Log("[Bedrock] 游戏主程序带有无法还原的导入补丁，跳过还原", ModBase.LogLevel.Hint);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 还原游戏主程序导入补丁失败", ModBase.LogLevel.Debug);
        }
    }

    private static void InjectModule(IntPtr processHandle, IntPtr loadLibrary, string dllPath)
    {
        var fileName = Path.GetFileName(dllPath);
        var bytes = Encoding.Unicode.GetBytes(dllPath + "\0");
        var remotePath = VirtualAllocEx(processHandle, IntPtr.Zero, (uint)bytes.Length, MemCommit | MemReserve,
            PageReadWrite);
        if (remotePath == IntPtr.Zero)
        {
            ModBase.Log($"[Bedrock] 无法在游戏进程中分配内存，跳过模组: {fileName}", ModBase.LogLevel.Hint);
            return;
        }

        var argumentOwnedByThread = false;
        try
        {
            if (!WriteProcessMemory(processHandle, remotePath, bytes, (uint)bytes.Length, out _))
            {
                ModBase.Log($"[Bedrock] 写入模组路径失败，跳过模组: {fileName}", ModBase.LogLevel.Hint);
                return;
            }

            var thread = CreateRemoteThread(processHandle, IntPtr.Zero, 0, loadLibrary, remotePath, 0, out _);
            if (thread == IntPtr.Zero)
            {
                ModBase.Log($"[Bedrock] 创建注入线程失败，跳过模组: {fileName}", ModBase.LogLevel.Hint);
                return;
            }

            argumentOwnedByThread = true;
            // BLoader 首次加载要做较多初始化（XUser/GDK 桥接），15 秒在慢机器上不够
            var exitCode = CompleteInjectionThread(thread,
                handle => WaitForSingleObject(handle, InjectionTimeoutMs),
                handle => GetExitCodeThread(handle, out var code)
                    ? code : throw new InvalidOperationException("无法读取 DLL 注入线程的退出状态。"),
                handle => CloseHandle(handle),
                () => VirtualFreeEx(processHandle, remotePath, 0, MemRelease));
            if (exitCode == 0)
                throw new BedrockModInjectionException(dllPath,
                    $"模组加载失败（DllMain 返回 FALSE 或缺少依赖）: {fileName}");
            ModBase.Log($"[Bedrock] 已注入模组: {fileName}", ModBase.LogLevel.Normal);
        }
        finally
        {
            if (!argumentOwnedByThread) VirtualFreeEx(processHandle, remotePath, 0, MemRelease);
        }
    }

    /// <summary>只在线程确认结束后释放远程参数；超时或等待失败由启动方结束本次创建的进程。</summary>
    internal static uint CompleteInjectionThread(IntPtr thread, Func<IntPtr, uint> wait,
        Func<IntPtr, uint> getExitCode, Action<IntPtr> close, Action releaseArgument)
    {
        var completed = false;
        try
        {
            var waitResult = wait(thread);
            if (waitResult == 0x102) throw new TimeoutException("DLL 模组注入超时，正在中止本次游戏启动。");
            if (waitResult != WaitObject0) throw new InvalidOperationException("无法确认 DLL 注入线程已经结束。");
            completed = true;
            return getExitCode(thread);
        }
        finally
        {
            try { if (completed) releaseArgument(); }
            finally { close(thread); }
        }
    }

    private sealed class InjectionProcessTerminationException()
        : InvalidOperationException("DLL 模组注入失败，且无法确认本次创建的游戏进程已终止；已中止启动。");

    internal static void AbortCreatedProcess(IntPtr process, Func<IntPtr, uint, uint> wait, Action<IntPtr> terminate)
    {
        if (wait(process, 0) == WaitObject0) return;
        terminate(process);
        // TerminateProcess 可能与自然退出竞争，以最终等待结果为准。
        if (wait(process, 5000) != WaitObject0) throw new InjectionProcessTerminationException();
    }

    /// <summary>等待目标进程完成加载器初始化，再按模块基址换算出远程 LoadLibraryW 地址。</summary>
    private static IntPtr WaitForRemoteLoadLibrary(int processId, int timeoutMs)
    {
        var localKernel32 = GetModuleHandleW("kernel32.dll");
        var localLoadLibrary = GetProcAddress(localKernel32, "LoadLibraryW");
        if (localKernel32 == IntPtr.Zero || localLoadLibrary == IntPtr.Zero) return IntPtr.Zero;

        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var remoteKernel32 = GetRemoteModuleBase(processId, "kernel32.dll");
            if (remoteKernel32 != IntPtr.Zero)
                return (IntPtr)((long)remoteKernel32 + ((long)localLoadLibrary - (long)localKernel32));
            if (Environment.TickCount64 >= deadline) return IntPtr.Zero;
            Thread.Sleep(1);
        }
    }

    private static IntPtr GetRemoteModuleBase(int processId, string moduleName)
    {
        var snapshot = CreateToolhelp32Snapshot(SnapModule | SnapModule32, (uint)processId);
        if (snapshot == InvalidHandleValue) return IntPtr.Zero;

        try
        {
            var entry = new MODULEENTRY32 { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32>() };
            if (!Module32FirstW(snapshot, ref entry)) return IntPtr.Zero;

            do
            {
                if (string.Equals(entry.szModule, moduleName, StringComparison.OrdinalIgnoreCase))
                    return entry.modBaseAddr;
            } while (Module32NextW(snapshot, ref entry));

            return IntPtr.Zero;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    #region 原生互操作

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint MemCommit = 0x00001000;
    private const uint MemReserve = 0x00002000;
    private const uint MemRelease = 0x00008000;
    private const uint PageReadWrite = 0x04;
    private const uint WaitObject0 = 0;
    private const uint SnapModule = 0x00000008;
    private const uint SnapModule32 = 0x00000010;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szModule;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExePath;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint flAllocationType,
        uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, uint nSize,
        out IntPtr lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, uint dwStackSize,
        IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out IntPtr lpThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SuspendThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32 lpme);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32 lpme);

    #endregion
}
