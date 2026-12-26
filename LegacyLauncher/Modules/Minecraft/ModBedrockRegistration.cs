using System;
using System.IO;
using System.Text;

namespace PCL;

internal static class ModBedrockRegistration
{
    private static readonly BedrockPackageRegistration Registration = new(script => Execute(script, false));
    private static readonly BedrockPackageRegistration Unregistration = new(script => Execute(script, true));

    private static string Execute(string script, bool uninstall)
    {
        // 只取 stdout：PowerShell 会把模块加载进度以 CLIXML 写到 stderr，
        // 混进 "Owned"/"Absent" 里会让注册结果永远无法确认（表现为“切换成功但校验失败”）
        var arguments = "-NoProfile -NonInteractive -EncodedCommand " +
                        Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var result = uninstall
            ? BedrockAppxDeployment.Uninstall(arguments, timeout: 300000)
            : ModBase.ShellAndGetResult("powershell.exe", arguments, timeout: 300000);
        if (!result.Succeeded) throw new ModBase.ProcessExecutionException(result);
        return result.StandardOutput;
    }

    internal static bool IsRegisteredFromDirectory(string packageName, string directory) =>
        Registration.IsRegisteredFromDirectory(packageName, directory);

    internal static void UnregisterPortable(string directory)
    {
        var identity = BedrockPackageRegistration.ReadIdentity(Path.Combine(directory, "AppxManifest.xml"));
        if (identity is not null) Unregistration.UnregisterFromDirectory(identity, directory);
    }
}
