using PCL.Core.App.Localization;
using PCL.Core.Utils.OS;

namespace PCL;

internal static class BedrockDeveloperModePrompt
{
    internal static bool CanRegister(out bool cancelLaunch)
    {
        // 只有用户明确选择直接启动才回退，关闭弹窗或前往设置均结束本次启动。
        cancelLaunch = true;
        var mode = WindowsDeveloperMode.Read();
        if (mode == DeveloperModeStatus.Enabled)
        {
            cancelLaunch = false;
            return true;
        }

        var choice = ModBase.RunInUiWait(() =>
        {
            // 等待注册检查期间可能已经切换了界面，不能在隐藏的窗口里等待用户回应。
            if (ModMain.frmMain is not { IsVisible: true } owner || System.Windows.Application.Current.MainWindow != owner)
                return 3;

            return ModMain.MyMsgBox(
                Lang.Text("Bedrock.DeveloperMode." + mode) + "\n\n" + Lang.Text("Bedrock.DeveloperMode.Fallback"),
                Lang.Text("Bedrock.DeveloperMode.Title"), Lang.Text("Bedrock.DeveloperMode.Open"),
                Lang.Text("Bedrock.DeveloperMode.Direct"), Lang.Text("Common.Action.Cancel"));
        });

        if (choice == 1)
        {
            try
            {
                WindowsDeveloperMode.OpenSettings();
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "无法打开 Windows 开发者设置", ModBase.LogLevel.Hint,
                    userSummary: Lang.Text("Bedrock.DeveloperMode.OpenFailed"));
            }
        }
        cancelLaunch = choice != 2;
        return false;
    }
}
