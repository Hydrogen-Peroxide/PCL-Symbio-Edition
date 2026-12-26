using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using PCL.Core.App.Localization;

namespace PCL;

internal sealed record BedrockAppxDeployment(string? Error, bool NewerVersionInstalled)
{
    internal sealed class DeploymentTimeoutException(Exception? cause = null)
        : TimeoutException(Lang.Text("Bedrock.Install.DeploymentTimeout"), cause);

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

    internal static void Install(string path)
    {
        if (Run(path, register: false).Error is { } message)
            throw new InvalidOperationException(message);
    }

    internal static async Task InstallDependencyAsync(string path, Func<string, Task> download)
    {
        var keepPackage = false;
        try
        {
            await download(path).ConfigureAwait(false);
            Install(path);
        }
        catch (DeploymentTimeoutException)
        {
            // PowerShell 退出不代表系统部署服务已经停止读取文件，交给系统临时目录后续清理。
            keepPackage = true;
            ModBase.Log($"[Bedrock] 部署超时，保留临时依赖包：{path}", ModBase.LogLevel.Normal);
            throw;
        }
        finally
        {
            if (!keepPackage)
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
        }
    }

    private static BedrockAppxDeployment Run(string path, bool register)
    {
        ModBase.ProcessExecutionResult result;
        try
        {
            result = ModBase.ShellAndGetResult("powershell.exe", GetArguments(path, register), timeout: 300000);
        }
        catch (TimeoutException ex)
        {
            throw new DeploymentTimeoutException(ex);
        }
        // 超时后系统部署可能仍在进行，不应继续卸载、改写清单或重新打包。
        if (result.TimedOut) throw new DeploymentTimeoutException();
        if (result.Succeeded) return new(null, false);

        var detail = ReadError(result);
        var code = Regex.Match(detail, @"(?i)(?:^|\bHRESULT\s*[:：=]?\s*)(0x8[0-9a-f]{7})\b").Groups[1];
        // 先定位系统错误码再限制长度，避免长路径把真正的部署原因挤出弹窗。
        if (detail.Length > 600)
        {
            var start = Math.Max(0, code.Index - 80);
            detail = (start > 0 ? "…" : "") + detail.Substring(start, Math.Min(600, detail.Length - start))
                + (start + 600 < detail.Length ? "…" : "");
        }
        if (detail.Length == 0) detail = Lang.Text("Application.Control.Loading.UnknownError");
        return new(Lang.Text("Bedrock.Install.DeploymentFailed", result.ExitCode, detail),
            register && code.Value.Equals("0x80073D06", StringComparison.OrdinalIgnoreCase));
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
            var end = stream.IndexOf(endTag, start, StringComparison.Ordinal);
            if (end < 0) break;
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
