using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using PCL.Core.App.Localization;
using PCL.Core.Utils.OS;

namespace PCL;

internal sealed record BedrockAppxDeployment(string? Error, bool NewerVersionInstalled)
{
    /// <summary>当前失败是否值得在卸载已安装版本后重试（包本身无法打开时不应重试）。</summary>
    internal bool Retryable { get; init; } = true;

    /// <summary>Windows 部署栈明确拒绝了安装包（带主错误码，可按需决定是否重试）。</summary>
    internal sealed class DeploymentFailedException(string message, bool retryable = true)
        : InvalidOperationException(message)
    {
        internal bool Retryable { get; } = retryable;
    }

    /// <summary>用户需要在 Windows 设置中完成操作（或主动取消），不是程序故障，不应上报为崩溃。</summary>
    internal sealed class InstallCancelledException(string message) : OperationCanceledException(message);

    internal sealed class DeploymentTimeoutException(bool dependency, Exception? cause = null)
        : TimeoutException(Lang.Text("Bedrock.Install.DeploymentTimeout"), cause)
    {
        internal bool IsDependency { get; } = dependency;
    }

    internal static bool IsBusy => BedrockDeploymentGuard.IsBusy;
    internal static string BusyMessage => BedrockDeploymentGuard.BootIdUnavailable
        ? Lang.Text("Bedrock.Install.BootIdUnavailable")
        : Lang.Text(BedrockDeploymentGuard.Unconfirmed
            ? "Bedrock.Install.DeploymentTimeout" : "Bedrock.Launching.Busy");
    internal static bool TrySnapshot(out long generation) => BedrockDeploymentGuard.TrySnapshot(out generation);
    internal static bool IsCurrent(long generation) => BedrockDeploymentGuard.IsCurrent(generation);

    internal static BedrockDeploymentGuard Reserve(Action<bool>? onDelayed = null, long? expectedGeneration = null) =>
        BedrockDeploymentGuard.TryBegin(onDelayed, expectedGeneration) ??
        throw new InvalidOperationException(BusyMessage);

    internal static async Task<bool> WaitForIdleAsync()
    {
        // 锁可能由另一进程持有，单靠本进程的完成事件无法得知何时可以重新扫描。
        while (!BedrockDeploymentGuard.Unconfirmed && !BedrockDeploymentGuard.BootIdUnavailable)
        {
            await Task.Delay(1000).ConfigureAwait(false);
            if (TrySnapshot(out _)) return true;
        }
        return false;
    }

    internal static async Task ExecuteInstallAsync(Action<bool> onDelayed, Func<Task> install)
    {
        using var guard = Reserve(onDelayed);
        await install().ConfigureAwait(false);
    }

    internal static void InstallWithFallback(Action install, Func<bool> canRetry, Action<Exception> prepareRetry,
        string? backupRoot = null, Action? beforeRestore = null, string? restoreTarget = null)
    {
        try
        {
            install();
        }
        catch (Exception ex) when (ex is not (DeploymentTimeoutException or DeploymentStartException or InstallCancelledException) &&
                                    ex is not DeploymentFailedException { Retryable: false })
        {
            if (!canRetry()) throw;
            prepareRetry(ex);
            install();
        }

        // 恢复失败不能进入安装重试，否则会再次卸载已部署成功的包。
        if (backupRoot is null) return;
        beforeRestore?.Invoke();
        ModBedrockUwp.RestorePackageData(backupRoot, restoreTarget);
    }

    private const string CompletedMarker = "PCL-APPX-COMPLETE";
    private const string ErrorPrefix = "PCL-APPX-ERROR:";
    internal bool Succeeded => Error is null;

    internal static string GetArguments(string path, bool register)
    {
        var literalPath = "'" + path.Replace("'", "''") + "'";
        // Windows PowerShell 即使指定 Text 也可能把进度写成 CLIXML，且控制台代码页不一定和启动器一致。
        var command = "$ProgressPreference='SilentlyContinue'; try { " +
            $"Add-AppxPackage -{(register ? "Register" : "Path")} {literalPath} -ErrorAction Stop" +
            "; [Console]::Out.WriteLine('" + CompletedMarker + "'); [Console]::Out.Flush()" +
            " } catch { [Console]::Out.WriteLine('" + ErrorPrefix +
            "' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($_.ToString()))); exit 1 }";
        return "-NoProfile -NonInteractive -OutputFormat Text -EncodedCommand " +
               Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
    }

    private sealed class DeploymentStartException(Exception? cause = null)
        : InvalidOperationException(Lang.Text(cause is null
            ? "Bedrock.Install.BootIdUnavailable"
            : "Bedrock.Install.DeploymentStartFailed"), cause);

    private static Task<ModBase.ProcessExecutionResult> StartCommand(string arguments, int timeout)
    {
        try
        {
            if (!BedrockDeploymentGuard.TryBeginPackageChange()) throw new DeploymentStartException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DeploymentStartException(ex);
        }

        try
        {
            return WindowsProcessExecution.ExecuteAsync("powershell.exe", arguments, timeout, null);
        }
        catch (Exception ex)
        {
            // 创建进程失败时 Windows 未收到部署请求，不能留下需要重启才能解除的记录。
            BedrockDeploymentGuard.EndPackageChange();
            throw new DeploymentStartException(ex);
        }
    }

    internal static ModBase.ProcessExecutionResult Uninstall(string arguments, int timeout = 120000) =>
        ExecuteCommand(arguments, timeout, false, null);

    internal static BedrockAppxDeployment Register(string manifestPath) => Run(manifestPath, register: true);

    internal static void Install(string path, TimeSpan? wait = null)
    {
        var result = Run(path, register: false, wait: wait);
        if (result.Error is { } message)
            throw new DeploymentFailedException(message, result.Retryable);
    }

    internal static async Task InstallDependencyAsync(string path, Func<string, Task> download, TimeSpan? wait = null)
    {
        var keepPackage = false;
        try
        {
            await download(path).ConfigureAwait(false);
            if (Run(path, register: false, dependency: true, wait: wait).Error is { } message)
                throw new InvalidOperationException(message);
        }
        catch (DeploymentTimeoutException)
        {
            // 无法确认外部进程退出时，不能删除系统可能仍在使用的文件。
            keepPackage = true;
            throw;
        }
        finally
        {
            if (!keepPackage) Cleanup(path);
        }
    }

    private static void Cleanup(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            ModBase.Log(ex, "[Bedrock] 清理临时依赖包失败", ModBase.LogLevel.Debug);
        }
    }

    private static ModBase.ProcessExecutionResult ExecuteCommand(string arguments, int timeout, bool dependency, TimeSpan? wait)
    {
        var operation = StartCommand(arguments, timeout);
        ModBase.ProcessExecutionResult result;
        try
        {
            // 界面提示不取消后台任务，迟到的成功也必须恢复备份并继续正常流程。
            using var deadline = new System.Threading.CancellationTokenSource();
            var delay = Task.Delay(wait ?? System.Threading.Timeout.InfiniteTimeSpan, deadline.Token);
            if (Task.WhenAny(operation, delay).GetAwaiter().GetResult() == delay)
            {
                try
                {
                    BedrockDeploymentGuard.NotifyDelayed(dependency);
                }
                catch (Exception ex)
                {
                    // 界面关闭时通知可能失败，不能因此提前释放部署锁或进入卸载重试。
                    ModBase.Log(ex, "[Bedrock] 更新部署等待提示失败", ModBase.LogLevel.Debug);
                }
            }
            else
            {
                deadline.Cancel();
            }
            result = operation.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            BedrockDeploymentGuard.MarkUnconfirmed();
            throw new DeploymentTimeoutException(dependency, ex);
        }
        if (result.TimedOut)
        {
            // 只有同步部署已明确返回成功、仅宿主退出超时时，才能继续恢复备份。
            if (wait != null && result.StandardOutput.Trim().Equals(CompletedMarker, StringComparison.Ordinal))
            {
                BedrockDeploymentGuard.EndPackageChange();
                return new ModBase.ProcessExecutionResult(0, false, result.StandardOutput, result.StandardError);
            }
            BedrockDeploymentGuard.MarkUnconfirmed();
            throw new DeploymentTimeoutException(dependency);
        }
        BedrockDeploymentGuard.EndPackageChange();
        return result;
    }

    private static BedrockAppxDeployment Run(string path, bool register, bool dependency = false, TimeSpan? wait = null)
    {
        var result = ExecuteCommand(GetArguments(path, register), 15 * 60 * 1000, dependency,
            wait ?? TimeSpan.FromMinutes(5));
        if (result.Succeeded) return new(null, false);

        var detail = ReadError(result);
        // 完整 PowerShell 输出（含内部堆栈、ActivityId）只写日志，界面与遥测只显示一条可读结论。
        ModBase.Log($"[Bedrock] 部署失败（退出码 {result.ExitCode}），原始信息：{detail}", ModBase.LogLevel.Normal);
        // 包路径可能回显在报错中，不能把文件名或路径中的十六进制数字当成降级依据。
        var searchable = string.IsNullOrEmpty(path) ? detail :
            detail.Replace(path, new string(' ', path.Length), StringComparison.OrdinalIgnoreCase);
        var codes = Regex.Matches(searchable, @"(?i)(?<![\\/\w.-])0x8[0-9a-f]{7}(?![\\/\w-]|\.\w)");
        var downgrade = register ? codes.FirstOrDefault(match =>
            match.Value.Equals("0x80073D06", StringComparison.OrdinalIgnoreCase)) : null;
        var code = (downgrade ?? codes.FirstOrDefault())?.Value;
        var reason = DescribeFailure(code);
        return new BedrockAppxDeployment(Lang.Text("Bedrock.Install.DeploymentFailed", result.ExitCode, reason),
            downgrade is not null)
        {
            Retryable = IsRetryable(code)
        };
    }

    /// <summary>
    ///     把 Windows 部署栈的多段错误收敛成一条可读结论。0x87EA0003 这类内部堆栈码与
    ///     ActivityId 只留在日志里，不再和主错误码一起塞进弹窗。
    /// </summary>
    private static string DescribeFailure(string? code)
    {
        var normalized = code?.ToLowerInvariant();
        var key = normalized switch
        {
            "0x80073cf0" => "Bedrock.Install.Error.OpenPackage",
            "0x80073cf3" => "Bedrock.Install.Error.Dependency",
            "0x80073cfb" => "Bedrock.Install.Error.Conflict",
            "0x80073d06" => "Bedrock.Install.Error.NewerInstalled",
            "0x80073cf9" or "0x80073cfa" or "0x800b0109" => "Bedrock.Install.Error.Signature",
            "0x80080203" or "0x80080204" => "Bedrock.Install.Error.InvalidPackage",
            _ => "Bedrock.Install.Error.Generic"
        };
        return Lang.Text(key, normalized ?? Lang.Text("Application.Control.Loading.UnknownError"));
    }

    /// <summary>包损坏、格式无效或签名问题在卸载旧版本后重试也不会成功。</summary>
    private static bool IsRetryable(string? code) =>
        code?.ToLowerInvariant() is not ("0x80073cf0" or "0x80080203" or "0x80080204"
            or "0x80073cf9" or "0x80073cfa" or "0x800b0109");

    private static string ReadError(ModBase.ProcessExecutionResult result)
    {
        var output = result.StandardOutput.Trim();
        var marker = output.LastIndexOf(ErrorPrefix, StringComparison.Ordinal);
        if (marker >= 0 && (marker == 0 || output[marker - 1] is '\r' or '\n'))
        {
            var payload = output[(marker + ErrorPrefix.Length)..];
            var lineEnd = payload.IndexOfAny(['\r', '\n']);
            if (lineEnd >= 0) payload = payload[..lineEnd];
            try
            {
                var message = Encoding.UTF8.GetString(Convert.FromBase64String(payload)).Trim();
                if (message.Length > 0) return message;
            }
            catch (FormatException)
            {
                // 输出被截断时只采用错误流，不能把编码后的载荷当作诊断信息。
            }
            output = "";
        }

        return (ReadStream(result.StandardError) + Environment.NewLine + ReadStream(output)).Trim();
    }

    private static string ReadStream(string stream)
    {
        // 模块导入或脚本解析可能在 catch 生效前就失败。只取错误文本，不反序列化 PowerShell 对象。
        const string endTag = "</Objs>";
        var messages = new StringBuilder();
        var offset = 0;
        while (offset < stream.Length)
        {
            var start = stream.IndexOf("<Objs", offset, StringComparison.Ordinal);
            var plain = stream[offset..(start < 0 ? stream.Length : start)].Replace("#< CLIXML", "").Trim();
            if (plain.Length > 0) messages.AppendLine(plain);
            if (start < 0) break;
            var next = stream.IndexOf("<Objs", start + 5, StringComparison.Ordinal);
            var limit = next < 0 ? stream.Length : next;
            var end = stream.IndexOf(endTag, start, limit - start, StringComparison.Ordinal);
            if (end < 0)
            {
                // 进度块可能被截断。只保留最后一行 XML 之后的纯文本，并继续解析后续独立的块。
                var fragment = stream[start..limit].Replace("#< CLIXML", "");
                var lastTag = fragment.LastIndexOf('<');
                var tail = fragment.IndexOfAny(['\r', '\n'], lastTag);
                if (tail >= 0) messages.AppendLine(fragment[tail..].Trim());
                offset = limit;
                continue;
            }
            offset = end + endTag.Length;
            try
            {
                var root = XElement.Parse(stream[start..offset]);
                foreach (var entry in root.Elements())
                {
                    if (!string.Equals((string?)entry.Attribute("S"), "Error", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var value = entry.Name.LocalName switch
                    {
                        "S" => entry.Value,
                        "Obj" => entry.Elements().FirstOrDefault(e => e.Name.LocalName == "ToString" &&
                            !string.IsNullOrWhiteSpace(e.Value))?.Value ??
                            entry.Descendants().FirstOrDefault(e => e.Name.LocalName == "S" &&
                                (string?)e.Attribute("N") == "Message" && !string.IsNullOrWhiteSpace(e.Value))?.Value,
                        _ => null
                    };
                    if (value is not null) messages.AppendLine(XmlConvert.DecodeName(value).Trim());
                }
            }
            catch (XmlException)
            {
                // 损坏的进度块不能掩盖其余错误或进程退出码。
            }
        }
        return messages.ToString().Trim();
    }
}
