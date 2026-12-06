using System.Reflection;
using System.IO;
using System.Text;
using System.Windows;
using PCL.Core.App;
using PCL.Core.App.Configuration;

namespace PCL;

/// <summary>
/// 复用当前进程完成新版与旧版壳层的窗口交接。
/// </summary>
internal static class LegacyLauncherSwitch
{
    private const string LegacyAssemblyName = "PCL-Symbio-Legacy.dll";
    private const string EmbeddedMarker = "PCLSE_LEGACY_DLL_V1";

    private static readonly object SyncRoot = new();
    private static Assembly? legacyAssembly;
    private static Window? legacyWindow;
    private static FormMain? modernWindow;
    private static bool switching;

    internal static bool TrySwitchToLegacy(FormMain current)
    {
        lock (SyncRoot)
        {
            if (switching) return false;
            switching = true;
        }

        Window? replacement = null;
        try
        {
            var host = GetHostType();
            if (host is null) return false;

            var bounds = CaptureBounds(current);
            replacement = legacyWindow ?? (Window?)host.GetMethod("CreateWindow")?.Invoke(null, [new Action<int>(RequestSwitch), new Func<bool, FrameworkElement>(bedrock => new MultiplayerLobbyView(bedrock))]);
            if (replacement is null) return false;

            ApplyBounds(replacement, bounds);
            replacement.Show();
            legacyWindow = replacement;
            modernWindow = current;
            Application.Current.MainWindow = replacement;
            Config.Preference.UseLegacyShell = true;
            current.Hide();
            replacement.Activate();
            ModBase.Log("[UI] 已在当前进程切换到旧版界面", ModBase.LogLevel.Debug);
            return true;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[UI] 切换旧版界面失败", ModBase.LogLevel.Hint);
            current.Show();
            Application.Current.MainWindow = current;
            replacement?.Hide();
            return false;
        }
        finally
        {
            lock (SyncRoot)
                switching = false;
        }
    }

    private static void RequestSwitch(int style)
    {
        if (style != 0 || legacyWindow is null || Application.Current.MainWindow != legacyWindow) return;
        var dispatcher = legacyWindow.Dispatcher;
        _ = dispatcher.InvokeAsync(() => TrySwitchToModern(legacyWindow));
    }

    private static bool TrySwitchToModern(Window oldWindow)
    {
        lock (SyncRoot)
        {
            if (switching) return false;
            switching = true;
        }

        var replacement = modernWindow;
        try
        {
            if (replacement is null) return false;
            var bounds = CaptureBounds(oldWindow);
            replacement.Show();
            ApplyBounds(replacement, bounds);
            Application.Current.MainWindow = replacement;
            oldWindow.Hide();
            Config.Preference.UseLegacyShell = false;
            replacement.Activate();
            ModBase.Log("[UI] 已在当前进程切换到新版界面", ModBase.LogLevel.Debug);
            return true;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[UI] 切换新版界面失败", ModBase.LogLevel.Hint);
            oldWindow.Show();
            Application.Current.MainWindow = oldWindow;
            replacement?.Hide();
            return false;
        }
        finally
        {
            lock (SyncRoot)
                switching = false;
        }
    }

    private static Type? GetHostType()
    {
        if (legacyAssembly is null)
        {
            var path = ExtractEmbeddedAssembly() ?? Path.Combine(AppContext.BaseDirectory, LegacyAssemblyName);
            if (!File.Exists(path)) return null;
            legacyAssembly = Assembly.LoadFrom(path);
        }
        return legacyAssembly.GetType("PCL.LegacyShellHost", throwOnError: false);
    }

    private static string? ExtractEmbeddedAssembly()
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath) || !File.Exists(processPath)) return null;

        try
        {
            var marker = Encoding.ASCII.GetBytes(EmbeddedMarker);
            using var stream = File.OpenRead(processPath);
            if (stream.Length < marker.Length + sizeof(long)) return null;

            stream.Seek(-sizeof(long), SeekOrigin.End);
            Span<byte> lengthBuffer = stackalloc byte[sizeof(long)];
            stream.ReadExactly(lengthBuffer);
            var payloadLength = BitConverter.ToInt64(lengthBuffer);
            var markerOffset = stream.Length - sizeof(long) - marker.Length;
            var payloadOffset = markerOffset - payloadLength;
            if (payloadLength <= 0 || payloadOffset < 0) return null;

            stream.Seek(markerOffset, SeekOrigin.Begin);
            Span<byte> markerBuffer = stackalloc byte[EmbeddedMarker.Length];
            stream.ReadExactly(markerBuffer);
            if (!marker.AsSpan().SequenceEqual(markerBuffer)) return null;

            var directory = Path.Combine(Path.GetTempPath(), "PCL-Symbio-Legacy", Environment.ProcessId.ToString());
            Directory.CreateDirectory(directory);
            var output = Path.Combine(directory, LegacyAssemblyName);
            stream.Seek(payloadOffset, SeekOrigin.Begin);
            using var outputStream = File.Create(output);
            var buffer = new byte[1024 * 1024];
            var remaining = payloadLength;
            while (remaining > 0)
            {
                var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read <= 0) throw new EndOfStreamException();
                outputStream.Write(buffer, 0, read);
                remaining -= read;
            }

            return output;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[UI] 提取内置旧版界面失败", ModBase.LogLevel.Debug);
            return null;
        }
    }

    private static (double Left, double Top, double Width, double Height, WindowState State) CaptureBounds(Window window)
    {
        var width = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        var height = window.ActualHeight > 0 ? window.ActualHeight : window.Height;
        return (window.Left, window.Top, width, height, window.WindowState);
    }

    private static void ApplyBounds(Window window, (double Left, double Top, double Width, double Height, WindowState State) bounds)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        if (bounds.Width > 0) window.Width = bounds.Width;
        if (bounds.Height > 0) window.Height = bounds.Height;
        if (!double.IsNaN(bounds.Left)) window.Left = bounds.Left;
        if (!double.IsNaN(bounds.Top)) window.Top = bounds.Top;
        window.WindowState = bounds.State;
    }
}
