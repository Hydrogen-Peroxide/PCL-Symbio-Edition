using System.Windows;

namespace PCL;

// 测试只加载被测控件，避免初始化启动器配置、动画、剪贴板和下载线程。
internal static class ModBase
{
    internal enum LoadState { Waiting, Loading, Finished, Failed, Aborted }
    internal static int GetUuid() => 1;
    internal static void ClipboardSet(string text, bool hint) => throw new NotSupportedException();
}

internal static class ModLoader
{
    internal sealed class LoaderBase
    {
        internal string name = "";
        internal ModBase.LoadState State { get; set; }
        internal bool ShowProgressPercentage { get; init; } = true;
        internal string? CompletionWarning { get; set; }
        internal double Progress { get; set; }
    }
}

internal static class SvgIconControlHelper
{
    internal static bool HasSvgIcon(string? name) => !string.IsNullOrWhiteSpace(name);
}

internal static class ModAnimation
{
    internal static bool AniExitsAnyControl() => true;
    internal static void AniStop(string name) { }
    internal static void AniStart(object[] data, string name) => throw new NotSupportedException();
    internal static object AaColor(FrameworkElement element, DependencyProperty property, string name, int time)
        => throw new NotSupportedException();
}

internal static class ModMain
{
    internal static void RaiseCustomEvent(MyMenuItem item) => throw new NotSupportedException();
}

internal enum HintType { Success }

internal static class HintService
{
    internal static void Hint(string text, HintType type) => throw new NotSupportedException();
}
