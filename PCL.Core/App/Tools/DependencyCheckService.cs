using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using PCL.Core.App.IoC;
using PCL.Core.App.Localization;
using PCL.Core.UI;

namespace PCL.Core.App.Tools;

[LifecycleScope("dependency-check", "依赖检查")]
[LifecycleService(LifecycleState.Running)]
public sealed partial class DependencyCheckService
{
    [LifecycleStart]
    private static async Task _StartAsync()
    {
        Context.Info(Lang.Text("Tools.Test.Dependency.Checking"));

        if (RuntimeInformation.OSArchitecture == Architecture.Arm64 &&
            await _IsOpenGlPackageMissingAsync().ConfigureAwait(false))
        {
            _OfferInstallation(Lang.Text("Tools.Test.Dependency.MissingMessage",
                Lang.Text("Tools.Test.Dependency.OpenGL")), "9nqpsl29bfff");
        }

        if (await Task.Run(() => ShouldOfferWebpExtension(DecodeWebp,
                ex => Context.Warn("无法确认 WebP 解码能力，跳过安装提示", ex))).ConfigureAwait(false))
        {
            _OfferInstallation(Lang.Text("Tools.Test.Dependency.WebpUnavailable"), "9pg2dk419drg");
        }
    }

    internal static void DecodeWebp(Stream sample)
    {
        // 系统或第三方 WIC 解码器也能提供 WebP 支持，商店包的安装状态不能代表实际解码能力。
        var decoder = BitmapDecoder.Create(sample, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var stride = (frame.Format.BitsPerPixel + 7) / 8;
        frame.CopyPixels(new byte[stride], stride, 0);
    }

    internal static bool ShouldOfferWebpExtension(Action<Stream> decode, Action<Exception> reportFailure)
    {
        const int componentNotFound = unchecked((int)0x88982F50);
        const int unknownImageFormat = unchecked((int)0x88982F07);
        // 使用固定的 1×1 WebP，避免文件损坏、网络或目录权限影响检测。
        using var sample = new MemoryStream(Convert.FromBase64String(
            "UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA"), writable: false);
        try
        {
            decode(sample);
            return false;
        }
        catch (Exception ex) when (ex.GetBaseException().HResult is componentNotFound or unknownImageFormat)
        {
            return true;
        }
        catch (Exception ex)
        {
            reportFailure(ex);
            return false;
        }
    }

    private static void _OfferInstallation(string message, string id)
    {
        var selection = MsgBoxWrapper.Show(message,
            buttons: [Lang.Text("Common.Action.Confirm"), Lang.Text("Tools.Test.Dependency.Later")]);
        if (selection != 1) return;

        Context.Info($"正在打开微软应用商店 (id = {id})");
        var psi = new ProcessStartInfo()
        {
            FileName = $"ms-windows-store://pdp?launch=true&productid={id}&mode=full",
            UseShellExecute = true
        };
        try
        {
            using var store = Process.Start(psi);
        }
        catch (Win32Exception ex)
        {
            Context.Warn("无法打开微软应用商店", ex);
        }
    }

    private static async Task<bool> _IsOpenGlPackageMissingAsync()
    {
        // 只有查询成功且未找到包时才返回专用退出码，避免把 PowerShell 故障误报为缺少依赖。
        const int missing = 10;
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -Command \"$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " +
                        "if (Get-AppxPackage -Name 'Microsoft.D3DMappingLayers' -ErrorAction Stop) { exit 0 }; " +
                        $"exit {missing}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };

        try
        {
            using var ps = Process.Start(psi);
            if (ps is null) return false;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await ps.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!ps.HasExited) ps.Kill();
                Context.Warn("查询 OpenGL 兼容包超时，跳过安装提示");
                return false;
            }
            if (ps.ExitCode is not (0 or missing))
                Context.Warn($"查询 OpenGL 兼容包失败，退出码 {ps.ExitCode}");
            return ps.ExitCode == missing;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Context.Warn("无法查询 OpenGL 兼容包，跳过安装提示", ex);
            return false;
        }
    }
}
