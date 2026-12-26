using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.UI;

namespace PCL;

public partial class BedrockInstanceExportView : IRefreshable
{
    public BedrockInstanceExportView()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshData();
        BtnRefresh.Click += (_, _) => RefreshData();
        BtnExport.Click += BtnExport_Click;
        BtnImport.Click += BtnImport_Click;
    }

    public void Refresh() => RefreshData();

    public void RefreshData()
    {
        var version = GetSelectedVersion();
        var installDirectory = ModBedrockInstance.GetInstanceFolder(
            ModBedrockInstance.VersionsDirectory, version);
        var addons = ModBedrockAddons.Scan();
        var plugins = ModBedrockManagedMods.Scan(installDirectory);

        TextName.HintText = Lang.Text("Bedrock.InstanceExport.DefaultName", version);
        TextVersion.HintText = Lang.Text("Bedrock.InstanceExport.DefaultVersion");
        PanSummary.Children.Clear();
        AddSummary(Lang.Text("Bedrock.InstanceExport.GameVersion"), version);
        AddSummary(Lang.Text("Bedrock.InstanceExport.Loader"),
            ModBedrockLoader.GetDisplayName(ModBedrockLoader.GetLoader(version)));
        AddSummary(Lang.Text("Bedrock.InstanceExport.Addons"), addons.Count.ToString());
        AddSummary(Lang.Text("Bedrock.InstanceExport.Plugins"), plugins.Count.ToString());
        AddSummary(Lang.Text("Bedrock.InstanceExport.AddonList"),
            string.Join("、", addons.Select(addon => addon.Name)));
        AddSummary(Lang.Text("Bedrock.InstanceExport.PluginList"),
            string.Join("、", plugins.Where(plugin => !plugin.IsRequired).Select(plugin => plugin.Name)));
    }

    private void AddSummary(string title, string value)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 7)
        };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            Width = 110,
            Opacity = 0.65
        });
        panel.Children.Add(new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap
        });
        PanSummary.Children.Add(panel);
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var name = string.IsNullOrWhiteSpace(TextName.Text) ? TextName.HintText : TextName.Text;
        var version = string.IsNullOrWhiteSpace(TextVersion.Text) ? TextVersion.HintText : TextVersion.Text;
        var path = SystemDialogs.SelectSaveFile(
            Lang.Text("Bedrock.InstanceExport.SelectSaveTitle"),
            $"{name} {version}",
            Lang.Text("Bedrock.InstanceExport.ZipFilter"));
        if (string.IsNullOrWhiteSpace(path)) return;

        BtnExport.IsEnabled = false;
        Task.Run(() =>
        {
            try
            {
                ModBedrockInstanceExport.Create(path, name, version);
                ModBase.RunInUi(() =>
                {
                    HintService.Hint(Lang.Text("Bedrock.InstanceExport.Success", path), HintType.Success);
                    ModBase.OpenExplorer(path);
                });
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "导出基岩版轻量实例失败", ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Bedrock.InstanceExport.Failed", ex.Message));
            }
            finally
            {
                ModBase.RunInUi(() => BtnExport.IsEnabled = true);
            }
        });
    }

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        var files = SystemDialogs.SelectFiles(
            Lang.Text("Bedrock.InstanceExport.ZipFilter"),
            Lang.Text("Bedrock.InstanceExport.SelectImportTitle"));
        if (files.Length == 0 || !ModBedrockInstanceExport.IsExportFile(files[0])) return;
        Import(files[0]);
    }

    private void Import(string path)
    {
        var summary = ModBedrockInstanceExport.GetSummary(path);
        if (ModMain.MyMsgBox(
                Lang.Text("Bedrock.InstanceExport.ImportConfirm", summary.Name, summary.GameVersion,
                    summary.Addons, summary.Plugins),
                Lang.Text("Bedrock.InstanceExport.Import"),
                Lang.Text("Common.Action.Continue"),
                Lang.Text("Common.Action.Cancel"), isWarn: true) != 1)
            return;

        BtnImport.IsEnabled = false;
        Task.Run(async () =>
        {
            try
            {
                var result = await ModBedrockInstanceExport.ImportAsync(path,
                        name => ModBase.RunInUi(() => HintService.Hint(
                            Lang.Text("Bedrock.InstanceExport.Downloading", name), log: false)))
                    .ConfigureAwait(false);
                ModBase.RunInUi(() =>
                {
                    HintService.Hint(
                        result.Failed == 0
                            ? Lang.Text("Bedrock.InstanceExport.ImportSuccess", result.PluginsInstalled,
                                result.AddonsInstalled)
                            : Lang.Text("Bedrock.InstanceExport.ImportPartial", result.PluginsInstalled,
                                result.AddonsInstalled, result.Failed,
                                string.Join(Environment.NewLine, result.ManualRequired)),
                        result.Failed == 0 ? HintType.Success : HintType.Warning);
                    RefreshData();
                });
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "导入基岩版轻量实例失败", ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Bedrock.InstanceExport.ImportFailed", ex.Message));
            }
            finally
            {
                ModBase.RunInUi(() => BtnImport.IsEnabled = true);
            }
        });
    }

    private static string GetSelectedVersion()
    {
        var version = Config.Launch.BedrockSelectedVersion;
        if (string.IsNullOrWhiteSpace(version)) version = ModBedrockInstance.SelectedVersionId;
        return version ?? "";
    }
}
