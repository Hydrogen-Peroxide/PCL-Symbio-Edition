using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using PCL.Core.App.Localization;
using PCL.Core.Logging;

namespace PCL;

/// <summary>
///     经典界面的附加包导入入口，行为与新 UI 的 BedrockAddonImportService 一致：
///     运行中拦截、批量导入、部分失败提示与缺失依赖提醒。
///     缺失依赖的在线下载依赖 ModBedrockAddonCatalog（含 ModDownload 巨型耦合），
///     经典界面暂不接入，仅列出清单提示手动处理。
/// </summary>
public static class BedrockAddonImportService
{
    public static void Import(IReadOnlyCollection<string> files, Action? refresh = null)
    {
        if (ModBedrockIsolation.IsAnyGameRunning())
        {
            HintService.Hint(Lang.Text("Bedrock.Instance.Addons.GameRunning"), HintType.Error);
            return;
        }

        _ = Task.Run(() =>
        {
            BedrockAddonImportResult result;
            try
            {
                result = ModBedrockAddons.Import(files);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ModBase.Log(ex, "导入基岩版附加包失败", ModBase.LogLevel.Hint);
                ModBase.RunInUi(() => HintService.Hint(
                    Lang.Text("Bedrock.Instance.Addons.ImportFailed"), HintType.Error));
                return;
            }

            ModBase.RunInUi(() =>
            {
                var type = result.Imported == 0
                    ? HintType.Error
                    : result.Failed > 0 || result.Unsupported > 0
                        ? HintType.Warning
                        : HintType.Success;
                var message = result.Failed > 0 || result.Unsupported > 0
                    ? Lang.Text("Bedrock.Instance.Addons.ImportPartial", result.Imported, result.Unsupported, result.Failed)
                    : Lang.Text("Bedrock.Instance.Addons.ImportSuccess", result.Imported);
                HintService.Hint(message, type);
                refresh?.Invoke();
            });

            PromptMissingDependencies(result.MissingDependencies);
        });
    }

    /// <summary>列出缺失的前置依赖；经典界面暂不支持在线下载，仅提示手动处理。</summary>
    private static void PromptMissingDependencies(IReadOnlyList<BedrockAddonDependency> dependencies)
    {
        if (dependencies.Count == 0) return;
        var list = string.Join(Environment.NewLine, dependencies.Select(dependency =>
        {
            var name = string.IsNullOrWhiteSpace(dependency.Name) ? dependency.Uuid : dependency.Name;
            var version = string.IsNullOrWhiteSpace(dependency.Version) ? "" : $" ({dependency.Version})";
            var requiredBy = string.IsNullOrWhiteSpace(dependency.RequiredBy) ? "" : $" → {dependency.RequiredBy}";
            return $"{name}{version}{requiredBy}";
        }));

        ModBase.RunInUiWait(() => ModMain.MyMsgBox(
            Lang.Text("Bedrock.Instance.Addons.MissingDependencies.ManualOnly", dependencies.Count, list),
            Lang.Text("Bedrock.Instance.Addons.MissingDependencies.Title"), isWarn: true));
    }
}
