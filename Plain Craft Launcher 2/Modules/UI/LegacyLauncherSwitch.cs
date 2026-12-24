using System.Reflection;
using System.IO;
using System.Runtime.InteropServices;
using System.IO.Compression;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PCL.Core.App;

namespace PCL;

/// <summary>
/// 复用当前进程完成新版与旧版壳层的窗口交接。
/// </summary>
internal static partial class LegacyLauncherSwitch
{
    private const string LegacyAssemblyName = "PCL-Symbio-Legacy.dll";
    private static ReadOnlySpan<byte> EmbeddedMarker => "PCLSE_LEGACY_DLL_V2"u8;
    private const int DwmwaTransitionsForcedDisabled = 3;
    private const int DwmwaCloak = 13;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, in int value, int size);

    private static readonly object SyncRoot = new();
    private static Assembly? legacyAssembly;
    private static Window? legacyWindow;
    private static Window? modernWindow;
    private static bool switching;

    internal static bool TrySwitchToLegacy(FormMain current, bool isStartup = false) =>
        TrySwitch(current, toLegacy: true, isStartup);

    private static void RequestSwitch(int style)
    {
        if (style != 0 || legacyWindow is not { } current || Application.Current.MainWindow != current) return;
        _ = current.Dispatcher.InvokeAsync(() =>
        {
            if (Application.Current.MainWindow == current) TrySwitch(current, toLegacy: false);
        });
    }

    private static bool TrySwitch(Window current, bool toLegacy, bool isStartup = false)
    {
        lock (SyncRoot)
        {
            if (switching) return false;
            switching = true;
        }

        var replacement = toLegacy ? legacyWindow : modernWindow;
        var wasTopmost = current.Topmost;
        nint sourceHandle = 0, targetHandle = 0;
        nint cloakedLegacy = 0;
        ShellSwitchTransition? transition = null;

        void CloakLegacy(nint handle)
        {
            // WPF 继续绘制供画刷采样，但不能让旧窗口从外置 Dock 周围透出来。
            if (SetDwmFlag(handle, DwmwaCloak, true)) cloakedLegacy = handle;
        }

        void RevealLegacy()
        {
            if (cloakedLegacy != 0 && SetDwmFlag(cloakedLegacy, DwmwaCloak, false))
                cloakedLegacy = 0;
        }

        void EndSwitch()
        {
            RevealLegacy();
            transition?.Dismiss();
            current.Topmost = wasTopmost;
            if (sourceHandle != 0) SetDwmFlag(sourceHandle, DwmwaTransitionsForcedDisabled, false);
            if (targetHandle != 0) SetDwmFlag(targetHandle, DwmwaTransitionsForcedDisabled, false);
            lock (SyncRoot)
                switching = false;
        }

        bool Rollback(Exception ex)
        {
            try
            {
                Application.Current.MainWindow = current;
                if (!toLegacy) RevealLegacy();
                if (!current.IsVisible) current.Show();
                if (replacement?.IsVisible == true) replacement.Hide();
                ModBase.Log(ex, "[UI] 切换启动器界面失败", ModBase.LogLevel.Hint);
                return false;
            }
            finally
            {
                EndSwitch();
            }
        }

        bool Complete(Window target)
        {
            try
            {
                if (!target.IsVisible) throw new InvalidOperationException("目标窗口已隐藏");
                if (toLegacy)
                {
                    RevealLegacy();
                    if (cloakedLegacy != 0) throw new InvalidOperationException("无法恢复目标窗口显示");
                }
                Application.Current.MainWindow = target;
                target.Activate();
                current.Hide();
                Config.Preference.UseLegacyShell = toLegacy;
                ModBase.Log(toLegacy ? "[UI] 已在当前进程切换到旧版界面" : "[UI] 已在当前进程切换到新版界面", ModBase.LogLevel.Debug);
            }
            catch (Exception ex)
            {
                return Rollback(ex);
            }
            EndSwitch();
            return true;
        }

        try
        {
            var bounds = CaptureBounds(current);
            transition = isStartup ? null : ShellSwitchTransition.Capture(current, toLegacy);

            void ShowWindow(Window target)
            {
                if (toLegacy && legacyWindow is null)
                    target.Resources.MergedDictionaries.Add(SymbioPalette.LegacyResources);
                replacement = target;
                ApplyBounds(target, bounds);
                // 复用的 HWND 在第一次重绘前可能仍保留上次隐藏时的内容。
                var showActivated = target.ShowActivated;
                if (!isStartup)
                {
                    // 系统的窗口淡入淡出会在 WPF 已出帧后继续播放，露出桌面或窗口底色。
                    sourceHandle = new WindowInteropHelper(current).Handle;
                    targetHandle = new WindowInteropHelper(target).EnsureHandle();
                    SetDwmFlag(sourceHandle, DwmwaTransitionsForcedDisabled, true);
                    SetDwmFlag(targetHandle, DwmwaTransitionsForcedDisabled, true);
                    if (toLegacy) CloakLegacy(targetHandle);
                    else transition?.Attach(target, current);
                    current.Topmost = true;
                    target.ShowActivated = false;
                }
                try
                {
                    target.Show();
                }
                finally
                {
                    target.ShowActivated = showActivated;
                }
            }

            if (replacement is not null)
            {
                ShowWindow(replacement);
            }
            else if (toLegacy)
            {
                Func<bool, (FrameworkElement View, Action<bool> SelectEdition)> createLobby = MultiplayerLobbyView.CreateForLegacy;
                var create = GetHostType()?.GetMethod("CreateWindow") ?? throw new MissingMethodException("LegacyShellHost.CreateWindow");
                create.Invoke(null, [new Action<int>(RequestSwitch), createLobby, isStartup, new Action<Window>(ShowWindow)]);
                legacyWindow = replacement;
                modernWindow = current;
            }
            if (replacement is null) throw new InvalidOperationException("未创建目标窗口");
            if (isStartup) return Complete(replacement);

            // 等新版画好覆盖层再从桌面隐藏旧窗，避免反向切换时直接露出新版首帧。
            void FinishAfterRender() => AfterRender(() => Complete(replacement));
            AfterRender(() =>
            {
                if (transition is null)
                {
                    FinishAfterRender();
                    return;
                }
                if (toLegacy) transition.Attach(current, replacement);
                else if (transition.IsVisible) CloakLegacy(sourceHandle);
                transition.Play(FinishAfterRender);
            });
            return true;
        }
        catch (Exception ex)
        {
            return Rollback(ex);
        }
    }

    private static bool SetDwmFlag(nint handle, int attribute, bool enabled)
    {
        // 不支持此属性时沿用系统行为，不能阻止界面切换。
        int value = enabled ? 1 : 0;
        return DwmSetWindowAttribute(handle, attribute, in value, sizeof(int)) >= 0;
    }

    private static void AfterRender(Action callback)
    {
        void OnRendering(object? sender, EventArgs args)
        {
            CompositionTarget.Rendering -= OnRendering;
            _ = Application.Current.Dispatcher.InvokeAsync(callback, DispatcherPriority.Loaded);
        }
        CompositionTarget.Rendering += OnRendering;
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
            var marker = EmbeddedMarker;
            using var stream = File.OpenRead(processPath);
            if (stream.Length < marker.Length + sizeof(long)) return null;

            stream.Seek(-sizeof(long), SeekOrigin.End);
            Span<byte> lengthBuffer = stackalloc byte[sizeof(long)];
            stream.ReadExactly(lengthBuffer);
            var payloadLength = BitConverter.ToInt64(lengthBuffer);
            var markerOffset = stream.Length - sizeof(long) - marker.Length;
            var payloadOffset = markerOffset - payloadLength;
            if (payloadLength <= 0 || payloadLength > markerOffset) return null;

            stream.Seek(markerOffset, SeekOrigin.Begin);
            Span<byte> markerBuffer = stackalloc byte[EmbeddedMarker.Length];
            stream.ReadExactly(markerBuffer);
            if (!marker.SequenceEqual(markerBuffer)) return null;

            var directory = Path.Combine(Path.GetTempPath(), "PCL-Symbio-Legacy", Environment.ProcessId.ToString());
            Directory.CreateDirectory(directory);
            var output = Path.Combine(directory, LegacyAssemblyName);
            stream.Seek(payloadOffset, SeekOrigin.Begin);
            // 只在切换到旧版时解压，避免新版启动时加载第二套界面。
            stream.ReadExactly(lengthBuffer);
            var expectedLength = BitConverter.ToInt64(lengthBuffer);
            if (expectedLength is <= 0 or > 64 * 1024 * 1024) return null;
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var outputStream = File.Create(output);
            var buffer = new byte[81920];
            while (expectedLength > 0)
            {
                int read = gzip.Read(buffer, 0, (int)Math.Min(expectedLength, buffer.Length));
                if (read == 0) throw new EndOfStreamException();
                outputStream.Write(buffer, 0, read);
                expectedLength -= read;
            }
            if (gzip.ReadByte() != -1) throw new InvalidDataException();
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
