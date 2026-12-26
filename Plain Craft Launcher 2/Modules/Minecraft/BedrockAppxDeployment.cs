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
    internal sealed class DeploymentTimeoutException(bool dependency, Task<ModBase.ProcessExecutionResult>? pending = null,
        Exception? cause = null) : TimeoutException(Lang.Text("Bedrock.Install.DeploymentTimeout"), cause)
    {
        internal bool IsDependency { get; } = dependency;
        internal Task<ModBase.ProcessExecutionResult>? Pending { get; } = pending;
    }

    internal static bool IsBusy => BedrockDeploymentGuard.IsBusy;

    internal static BedrockDeploymentGuard Reserve() =>
        BedrockDeploymentGuard.TryBegin() ?? throw new InvalidOperationException(Lang.Text("Bedrock.Launching.Busy"));

    internal static async Task ObserveAsync(DeploymentTimeoutException timeout)
    {
        if (timeout.Pending is null) return;
        try
        {
            var result = await timeout.Pending.ConfigureAwait(false);
            ModBase.Log($"[Bedrock] 超时的部署命令已退出，退出码 {result.ExitCode}", ModBase.LogLevel.Normal);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 等待超时部署结束时发生异常", ModBase.LogLevel.Normal);
        }
    }

    internal static void InstallWithFallback(Action install, Func<bool> canRetry, Action<Exception> prepareRetry)
    {
        try
        {
            install();
        }
        catch (Exception ex) when (ex is not DeploymentTimeoutException)
        {
            if (!canRetry()) throw;
            prepareRetry(ex);
            install();
        }
    }

    private const string ErrorPrefix = "PCL-APPX-ERROR:";
    internal bool Succeeded => Error is null;

    internal static string GetArguments(string path, bool register)
    {
        var literalPath = "'" + path.Replace("'", "''") + "'";
        // Windows PowerShell 即使指定 Text 也可能把进度写成 CLIXML，且控制台代码页不一定和启动器一致。
        var command = "$ProgressPreference='SilentlyContinue'; try { " +
            $"Add-AppxPackage -{(register ? "Register" : "Path")} {literalPath} -ErrorAction Stop" +
            " } catch { [Console]::Out.WriteLine('" + ErrorPrefix +
            "' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($_.ToString()))); exit 1 }";
        return "-NoProfile -NonInteractive -OutputFormat Text -EncodedCommand " +
               Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
    }

    internal static BedrockAppxDeployment Register(string manifestPath) => Run(manifestPath, register: true);

    internal static void Install(string path, TimeSpan? wait = null)
    {
        if (Run(path, register: false, wait: wait).Error is { } message)
            throw new InvalidOperationException(message);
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
        catch (DeploymentTimeoutException timeout)
        {
            // 仅当同步部署命令实际结束后才可删除它仍在读取的临时文件。
            keepPackage = true;
            if (timeout.Pending is { } pending) _ = CleanupAfterExitAsync(pending, path);
            throw;
        }
        finally
        {
            if (!keepPackage) Cleanup(path);
        }
    }

    private static async Task CleanupAfterExitAsync(Task<ModBase.ProcessExecutionResult> pending, string path)
    {
        try
        {
            if (!(await pending.ConfigureAwait(false)).TimedOut) Cleanup(path);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 无法确认依赖部署是否结束，保留安装包", ModBase.LogLevel.Debug);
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

    private static BedrockAppxDeployment Run(string path, bool register, bool dependency = false, TimeSpan? wait = null)
    {
        // 终止 PowerShell 并不能取消 Windows 已接收的部署。保留命令句柄，等同步的 Add-AppxPackage 返回。
        var operation = WindowsProcessExecution.ExecuteAsync("powershell.exe", GetArguments(path, register),
            System.Threading.Timeout.Infinite, null);
        ModBase.ProcessExecutionResult result;
        try
        {
            result = operation.WaitAsync(wait ?? TimeSpan.FromMinutes(5)).GetAwaiter().GetResult();
        }
        catch (TimeoutException ex)
        {
            throw new DeploymentTimeoutException(dependency, operation.IsFaulted ? null : operation, ex);
        }
        if (result.TimedOut) throw new DeploymentTimeoutException(dependency);
        if (result.Succeeded) return new(null, false);

        var detail = ReadError(result);
        // 包路径可能回显在报错中，不能把文件名或路径中的十六进制数字当成降级依据。
        var searchable = string.IsNullOrEmpty(path) ? detail :
            detail.Replace(path, new string(' ', path.Length), StringComparison.OrdinalIgnoreCase);
        var codes = Regex.Matches(searchable, @"(?i)(?<![\\/\w.-])0x8[0-9a-f]{7}(?![\\/\w-]|\.\w)");
        var downgrade = register ? codes.FirstOrDefault(match =>
            match.Value.Equals("0x80073D06", StringComparison.OrdinalIgnoreCase)) : null;
        var code = downgrade ?? codes.FirstOrDefault();
        // 先定位系统错误码再限制长度，避免长路径把真正的部署原因挤出弹窗。
        if (detail.Length > 600)
        {
            var start = Math.Max(0, (code?.Index ?? 0) - 80);
            detail = (start > 0 ? "…" : "") + detail.Substring(start, Math.Min(600, detail.Length - start))
                + (start + 600 < detail.Length ? "…" : "");
        }
        if (detail.Length == 0) detail = Lang.Text("Application.Control.Loading.UnknownError");
        return new(Lang.Text("Bedrock.Install.DeploymentFailed", result.ExitCode, detail), downgrade is not null);
    }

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
