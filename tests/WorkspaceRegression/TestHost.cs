using System.Windows;
using System.Windows.Controls;

namespace PCL;

public static class ModBase
{
    public enum LoadState { Waiting, Loading, Finished, Failed, Aborted }
    public enum LogLevel { Feedback }

    internal static void RunInUi(Action action)
    {
        var dispatcher = Application.Current.Dispatcher;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    internal static void RunInUiWait(Action action) => Application.Current.Dispatcher.Invoke(action);
    internal static void Log(Exception ex, string message, LogLevel level, string userSummary) =>
        throw new InvalidOperationException(message, ex);
}

public static class ModLoader
{
    public class LoaderBase
    {
        public ModBase.LoadState State { get; private set; }
        public readonly string name = "Workspace regression loader";
        public event Action<LoaderBase>? PreviewFinish;
        public event Action<LoaderBase, ModBase.LoadState, ModBase.LoadState>? OnStateChangedUi;

        public void Start(object? input = null, bool isForceRestart = false) => ChangeState(ModBase.LoadState.Loading);

        internal void Finish()
        {
            PreviewFinish?.Invoke(this);
            ChangeState(ModBase.LoadState.Finished);
        }

        private void ChangeState(ModBase.LoadState next)
        {
            var previous = State;
            State = next;
            ModBase.RunInUi(() => OnStateChangedUi?.Invoke(this, next, previous));
        }
    }

    public sealed class LoaderTask : LoaderBase
    {
        public object? StartGetInputNoType(object? input, Func<object>? getInput) => input ?? getInput?.Invoke();
    }
}

public sealed class LoadingIndicator : Button
{
    public ModLoader.LoaderBase? State { get; set; }
}

internal sealed class SettingsGroupPanel : StackPanel
{
    public void Regroup() { }
}

internal sealed class WorkspaceCard : ContentControl;
internal sealed class SettingsCard : ContentControl;
internal sealed class SettingsExpander : ContentControl;
internal sealed class SymbioNotice : ContentControl;
internal sealed class SymbioButton : Button;
internal sealed class ShellStylePicker : ContentControl;

internal sealed class ProminentAction : Button
{
    public bool Show { get; set; }
}

internal static class SymbioMotion
{
    // 测试主动结束退场，避免依赖系统的动效配置或渲染帧率。
    internal static readonly Queue<Action> PendingExits = new();
    internal static readonly object PageEntrance = new();

    internal static void ExitDepth(FrameworkElement element, double drift, double scale, Action completed) =>
        PendingExits.Enqueue(completed);

    internal static void EnterPage(FrameworkElement element, double rise, double scale, object spring, bool cache) { }
    internal static void Reset(FrameworkElement element) { }
    internal static void Stagger(IEnumerable<UIElement> items) { }
    internal static TimeSpan StaggerDuration(int count) => TimeSpan.FromMilliseconds(25);
}
