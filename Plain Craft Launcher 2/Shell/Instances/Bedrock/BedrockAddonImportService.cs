using PCL.Core.App.Localization;
using PCL.Core.UI;

namespace PCL;

internal static class BedrockAddonImportService
{
    public static void Import(IReadOnlyCollection<string> files, Action? refresh = null)
    {
        if (ModBedrockIsolation.IsAnyGameRunning())
        {
            HintService.Hint(Lang.Text("Bedrock.Instance.Addons.GameRunning"), HintType.Error);
            return;
        }

        _ = Task.Run(async () =>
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

            await PromptMissingDependenciesAsync(result.MissingDependencies, refresh).ConfigureAwait(false);
        });
    }

    private static async Task PromptMissingDependenciesAsync(IReadOnlyList<BedrockAddonDependency> dependencies,
        Action? refresh)
    {
        if (dependencies.Count == 0) return;
        var list = string.Join(Environment.NewLine, dependencies.Select(dependency =>
        {
            var name = string.IsNullOrWhiteSpace(dependency.Name) ? dependency.Uuid : dependency.Name;
            var version = string.IsNullOrWhiteSpace(dependency.Version) ? "" : $" ({dependency.Version})";
            var requiredBy = string.IsNullOrWhiteSpace(dependency.RequiredBy) ? "" : $" ← {dependency.RequiredBy}";
            return $"{name}{version}{requiredBy}";
        }));

        var hasNamedDependency = dependencies.Any(dependency => !string.IsNullOrWhiteSpace(dependency.Name));
        if (!hasNamedDependency)
        {
            ModBase.RunInUiWait(() => ModMain.MyMsgBox(
                Lang.Text("Bedrock.Instance.Addons.MissingDependencies.ManualOnly", dependencies.Count, list),
                Lang.Text("Bedrock.Instance.Addons.MissingDependencies.Title"), isWarn: true));
            return;
        }

        var download = ModBase.RunInUiWait(() => ModMain.MyMsgBox(
            Lang.Text("Bedrock.Instance.Addons.MissingDependencies.Message", dependencies.Count, list),
            Lang.Text("Bedrock.Instance.Addons.MissingDependencies.Title"),
            Lang.Text("Bedrock.Instance.Addons.MissingDependencies.Download"),
            Lang.Text("Common.Action.Cancel"), isWarn: true) == 1);
        if (!download) return;

        try
        {
            var result = await ModBedrockAddonCatalog.InstallDependenciesAsync(dependencies,
                    name => ModBase.RunInUi(() =>
                        HintService.Hint(Lang.Text("Bedrock.Instance.Addons.MissingDependencies.Downloading", name),
                            log: false)))
                .ConfigureAwait(false);
            ModBase.RunInUi(() =>
            {
                if (result.Failed == 0)
                {
                    HintService.Hint(
                        Lang.Text("Bedrock.Instance.Addons.MissingDependencies.Success", result.Downloaded),
                        HintType.Success);
                }
                else
                {
                    var manual = result.ManualRequired.Count == 0
                        ? ""
                        : Environment.NewLine + string.Join(Environment.NewLine, result.ManualRequired);
                    HintService.Hint(
                        Lang.Text("Bedrock.Instance.Addons.MissingDependencies.Partial", result.Downloaded,
                            result.Failed, manual), HintType.Warning);
                }

                refresh?.Invoke();
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ModBase.Log(ex, "下载基岩版附加包依赖失败", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Bedrock.Instance.Addons.MissingDependencies.Failed"));
        }
    }
}
