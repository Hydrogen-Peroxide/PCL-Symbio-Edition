using System.Diagnostics;

// Only compiled into this regression executable. Never run real PowerShell or game processes.
namespace PCL;

public static class ModBase
{
    public enum LoadState { Waiting, Loading, Finished, Failed, Aborted }
    public sealed class SafeList<T> : List<T>
    {
        public SafeList() { }
        public SafeList(IEnumerable<T> items) : base(items) { }
    }

    public static Task LastWorker { get; private set; } = Task.CompletedTask;
    public static void RunInNewThread(Action action, string name) => LastWorker = Task.Run(action);

    public enum LogLevel { Normal, Debug }
    internal static readonly Queue<string> Responses = new();
    internal static readonly Queue<(bool Register, ProcessExecutionResult? Result)> Deployments = new();
    internal static readonly List<string> Commands = [];
    internal static bool FailRemovalTimeout;

    internal static readonly List<string> Logs = [];
    public static void Log(string message, LogLevel level = LogLevel.Normal) { Logs.Add(message); }

    public static void Log(Exception ex, string message, LogLevel level) { }
    public static int GetUuid() => 1;
    public static string GetFileNameFromPath(string path) => Path.GetFileName(path);

    public sealed class FileChecker(long minSize, string? hash = null)
    {
        public bool canUseExistsFile = true;
        public string? Check(string path)
        {
            if (!File.Exists(path)) return "missing";
            if (new FileInfo(path).Length < minSize) return "empty";
            using var stream = File.OpenRead(path);
            if (!string.IsNullOrEmpty(hash) && !Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(stream))
                .Equals(hash, StringComparison.OrdinalIgnoreCase)) return "hash";
            return null;
        }
    }

    public sealed record ProcessExecutionResult(int ExitCode, bool TimedOut, string StandardOutput, string StandardError)
    {
        public bool Succeeded => !TimedOut && ExitCode == 0;
        public string Output => StandardOutput + StandardError;
    }

    public static ProcessExecutionResult ShellAndGetResult(string fileName, string arguments = "", int timeout = 1000000,
        string? workingDirectory = null)
    {
        Commands.Add(arguments);
        if (FailRemovalTimeout && arguments.Contains("Remove-AppxPackage", StringComparison.Ordinal))
            throw new TimeoutException("Unconfirmed removal");
        if (fileName == "powershell.exe" && Deployments.TryDequeue(out var deployment))
        {
            const string marker = "-EncodedCommand ";
            var offset = arguments.IndexOf(marker, StringComparison.Ordinal);
            if (offset < 0) throw new Exception("Missing encoded deployment command.");
            var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(arguments[(offset + marker.Length)..]));
            var operation = deployment.Register ? "-Register" : "-Path";
            if (!script.Contains("Add-AppxPackage " + operation + " ", StringComparison.Ordinal))
                throw new Exception("Expected AppX operation " + operation);
            return deployment.Result ?? throw new TimeoutException("timeout", new InvalidOperationException("job still active"));
        }
        if (fileName != "powershell.exe" || Responses.Count == 0)
            throw new InvalidOperationException("Unexpected shell command: " + arguments);
        return new ProcessExecutionResult(0, false, Responses.Dequeue(), "");
    }

    public static string ShellAndGetOutput(string fileName, string arguments = "", int timeout = 1000000)
        => ShellAndGetResult(fileName, arguments, timeout).Output;

    public static string ShellAndGetOutputChecked(string fileName, string arguments = "", int timeout = 1000000,
        string? workingDirectory = null) => ShellAndGetResult(fileName, arguments, timeout, workingDirectory).Output;
}

// 这里不能实际部署游戏包；真实进程树超时清理由 tests/LauncherServicesRegression/Program.cs 验证。
internal static class WindowsProcessExecution
{
    internal static Task<ModBase.ProcessExecutionResult>? Next;
    internal static bool FailStart;

    internal static Task<ModBase.ProcessExecutionResult> ExecuteAsync(string fileName, string arguments, int timeout, string? directory)
    {
        if (FailStart) throw new System.ComponentModel.Win32Exception(2);
        if (timeout is not (120000 or 300000 or 900000)) throw new Exception("Unexpected deployment deadline.");
        if (Interlocked.Exchange(ref Next, null) is { } delayed) return delayed;
        try
        {
            return Task.FromResult(ModBase.ShellAndGetResult(fileName, arguments, timeout, directory));
        }
        catch (TimeoutException ex)
        {
            return Task.FromException<ModBase.ProcessExecutionResult>(ex);
        }
    }
}

internal sealed class Process
{
    public static Process[] GetProcessesByName(string name) => [];
    public static Process? Start(ProcessStartInfo info) => throw new InvalidOperationException("Unexpected process launch.");
    public void Kill() => throw new InvalidOperationException("Unexpected process termination.");
    public bool WaitForExit(int milliseconds) => throw new InvalidOperationException("Unexpected process wait.");
}
