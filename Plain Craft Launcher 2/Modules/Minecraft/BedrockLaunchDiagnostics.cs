namespace PCL;

public sealed record BedrockModInjectionFailure(string ModPath, string Reason);

/// <summary>
///     注入失败后可能退回无模组启动，调用方仍需要知道是哪一个 DLL 出错，才能给出停用建议。
/// </summary>
public static class BedrockLaunchDiagnostics
{
    private static readonly object Gate = new();
    private static List<BedrockModInjectionFailure> failures = [];

    public static void BeginLaunch()
    {
        lock (Gate)
        {
            failures = [];
        }
    }

    // 诊断只考虑当前启动结果，超时和取消不能污染下一次启动。
    internal static bool ShouldSuggest(bool launchFailed)
    {
        lock (Gate) return launchFailed || failures.Count > 0;
    }

    public static void RecordFailure(string modPath, string reason)
    {
        lock (Gate)
        {
            if (failures.Any(item => string.Equals(item.ModPath, modPath, StringComparison.OrdinalIgnoreCase)))
                return;
            failures.Add(new(modPath, reason));
        }
    }

    public static IReadOnlyList<BedrockModInjectionFailure> GetFailures()
    {
        lock (Gate)
        {
            return failures.ToList();
        }
    }
}
