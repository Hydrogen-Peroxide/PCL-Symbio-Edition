using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCL.Core.App;
using PCL.Core.App.Localization;

namespace PCL;

public partial class BedrockInstanceExportView : IRefreshable
{
    private string? exportIconPath;
    private string? renderedInstance;

    public BedrockInstanceExportView()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadExportContext();
        BtnRefresh.Click += (_, _) =>
        {
            exportIconPath = null;
            RefreshData();
        };
        BtnExport.Click += BtnExport_Click;
        BtnImport.Click += BtnImport_Click;
        BtnChooseIcon.Click += BtnChooseIcon_Click;
        BtnDefaultIcon.Click += BtnDefaultIcon_Click;
    }

    public void Refresh() => RefreshData();

    public void RefreshData()
    {
        var version = GetSelectedVersion();
        var installDirectory = ModBedrockInstance.GetInstanceFolder(
            ModBedrockInstance.VersionsDirectory, version);
        var addons = ModBedrockAddons.Scan();
        var plugins = ModBedrockManagedMods.Scan(installDirectory);
        if (exportIconPath is not null)
        {
            ImgIcon.Address = exportIconPath;
            renderedInstance = version;
            BtnDefaultIcon.IsEnabled = true;
        }

        TextName.HintText = string.IsNullOrWhiteSpace(version)
            ? ""
            : ModBedrockInstance.GetDisplayName(ModBedrockInstance.VersionsDirectory, version);
        TextVersion.HintText = BedrockModpackExport.DefaultVersion;
        BtnExport.IsEnabled = !string.IsNullOrWhiteSpace(version);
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
        // 水平 StackPanel 会以无限宽度测量文字，长名称需要受卡片剩余宽度约束才能换行。
        var row = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star) });
        row.Children.Add(new TextBlock
        {
            Text = title,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 12, 0),
            Opacity = 0.65
        });
        var valueText = new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(valueText, 1);
        row.Children.Add(valueText);
        PanSummary.Children.Add(row);
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var instanceId = GetSelectedVersion();
        if (string.IsNullOrWhiteSpace(instanceId)) return;
        var name = string.IsNullOrWhiteSpace(TextName.Text) ? TextName.HintText : TextName.Text;
        var version = string.IsNullOrWhiteSpace(TextVersion.Text) ? TextVersion.HintText : TextVersion.Text;

        BtnExport.IsEnabled = false;
        try
        {
            await BedrockModpackExport.ExportWithDialogAsync(instanceId, name, version, exportIconPath);
        }
        finally
        {
            BtnExport.IsEnabled = !string.IsNullOrWhiteSpace(GetSelectedVersion());
        }
    }

    private void BtnImport_Click(object sender, RoutedEventArgs e) => ModMain.frmMain.ImportBedrockModpack();

    private async void LoadExportContext()
    {
        // 从实例操作页刷新进入导出时也要读取原封面；初次挂载不重置用户输入的版本和名称。
        var instanceId = GetSelectedVersion();
        var icon = await Task.Run(() => BedrockInstanceIcon.GetPath(ModBedrockInstance.VersionsDirectory, instanceId));
        if (!IsLoaded || GetSelectedVersion() != instanceId || renderedInstance == instanceId) return;
        exportIconPath = icon;
        ImgIcon.Address = icon;
        renderedInstance = instanceId;
        BtnDefaultIcon.IsEnabled = icon is not null;
    }

    private void BtnChooseIcon_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Lang.Text("Bedrock.InstanceExport.IconDialogTitle"),
            Filter = Lang.Text("Bedrock.InstanceExport.IconFilter"),
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            BedrockInstanceIcon.Validate(dialog.FileName);
            exportIconPath = dialog.FileName;
            ImgIcon.Address = exportIconPath;
            renderedInstance = GetSelectedVersion();
            BtnDefaultIcon.IsEnabled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            HintService.Hint(Lang.Text("Bedrock.InstanceExport.InvalidIcon"), HintType.Error);
        }
    }

    private void BtnDefaultIcon_Click(object sender, RoutedEventArgs e)
    {
        exportIconPath = BedrockInstanceIcon.GetPath(ModBedrockInstance.VersionsDirectory, GetSelectedVersion());
        ImgIcon.Address = exportIconPath;
        renderedInstance = GetSelectedVersion();
        BtnDefaultIcon.IsEnabled = exportIconPath is not null;
    }

    private static string GetSelectedVersion()
    {
        var version = Config.Launch.BedrockSelectedVersion;
        if (string.IsNullOrWhiteSpace(version)) version = ModBedrockInstance.SelectedVersionId;
        return version ?? "";
    }
}
