using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using PCL.Core.App.Essentials;
using PCL.Core.App.Localization;
#if LEGACY_LAUNCHER
using SelectionRow = PCL.MyListItem;
#endif

namespace PCL;

internal static class TelemetryConsentDialog
{
    internal static void Schedule(FormMain owner)
    {
        // 冷启动可能先创建新版窗口再切换到经典界面，等切换结束后只让当前窗口弹出。
        owner.Dispatcher.InvokeAsync(() =>
        {
            if (!owner.IsVisible || Application.Current?.MainWindow != owner) return;
            try
            {
                TelemetryConsent.PromptIfNeeded(() => ModMain.MyMsgBoxMultiSelect(
                    [
                        CreateOption(Lang.Text("Setup.Misc.Telemetry.Consent.Crashes"),
                            Lang.Text("Setup.Misc.Telemetry.Consent.Crashes.Info"),
                            Lang.Text("Setup.Misc.Telemetry.Crashes.ToolTip")),
                        CreateOption(Lang.Text("Setup.Misc.Telemetry.Consent.Usage"),
                            Lang.Text("Setup.Misc.Telemetry.Consent.Usage.Info"),
                            Lang.Text("Setup.Misc.Telemetry.Usage.ToolTip"))
                    ],
                    title: Lang.Text("Setup.Misc.Telemetry.Consent.Title"),
                    button1: Lang.Text("Setup.Misc.Telemetry.Consent.Enable"),
                    button2: Lang.Text("Setup.Misc.Telemetry.Consent.Decline"),
                    caption: Lang.Text("Setup.Misc.Telemetry.Consent.Body")));
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[Start] 匿名遥测选择弹窗显示失败", ModBase.LogLevel.Debug);
            }
        }, DispatcherPriority.ContextIdle);
    }

    private static SelectionRow CreateOption(string title, string info, string details)
    {
        var row = new SelectionRow { Title = title, Info = info, ToolTip = details, PaddingLeft = 26, Height = 50 };
        // 普通多选行只有选中时才出现色条，首次询问时也要能看出这两项可以独立勾选。
        var check = new CheckBox
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(check, title);
        Grid.SetColumn(check, 1);
        Grid.SetRowSpan(check, Math.Max(1, row.RowDefinitions.Count));
        row.Children.Add(check);
        row.Changed += (_, _) => check.IsChecked = row.Checked;
        check.Checked += (_, _) => row.Checked = true;
        check.Unchecked += (_, _) => row.Checked = false;
        return row;
    }
}
