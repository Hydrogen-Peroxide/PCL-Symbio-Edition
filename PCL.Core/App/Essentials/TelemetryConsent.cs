using System;
using System.Collections.Generic;
using System.Linq;
using PCL.Core.App.IoC;

namespace PCL.Core.App.Essentials;

public static class TelemetryConsent
{
    private static bool _promptOpen;

    private static bool NeedsChoice =>
        !Lifecycle.HasShutdownStarted && States.System.LauncherEula && TelemetryService.IsConfigured &&
        !States.System.TelemetryConsentAnswered &&
        !Config.System.TelemetryCrashes && !Config.System.TelemetryUsage &&
        Config.System.TelemetryCrashesConfig.IsDefault() && Config.System.TelemetryUsageConfig.IsDefault();

    public static void PromptIfNeeded(Func<IReadOnlyCollection<int>?> showDialog)
    {
        // 两套界面共用 UI 线程，模态弹窗的嵌套消息循环可能再次进入启动流程。
        if (_promptOpen || !NeedsChoice) return;
        _promptOpen = true;
        try
        {
            var selected = showDialog();
            // 退出或等待弹窗期间用户已手动修改设置时，不再写入旧选择。
            if (!NeedsChoice) return;
            var (crashes, usage) = GetSelection(selected);
            if (crashes) Config.System.TelemetryCrashes = true;
            if (usage) Config.System.TelemetryUsage = true;
            States.System.TelemetryConsentAnswered = true;
        }
        finally
        {
            _promptOpen = false;
        }
    }

    internal static (bool Crashes, bool Usage) GetSelection(IReadOnlyCollection<int>? selected)
    {
        return (selected?.Contains(0) == true, selected?.Contains(1) == true);
    }
}
