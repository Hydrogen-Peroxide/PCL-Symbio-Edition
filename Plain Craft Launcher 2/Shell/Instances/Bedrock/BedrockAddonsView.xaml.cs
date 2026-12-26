using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.UI;

namespace PCL;

public partial class BedrockAddonsView : IRefreshable
{
    public BedrockAddonsView()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshData();
        BtnImport.Click += BtnImport_Click;
        BtnRefresh.Click += (_, _) => RefreshData();
        BtnOpen.Click += (_, _) => OpenFolder(ModBedrockAddons.DataDirectory);
    }

    public void Refresh() => RefreshData();

    public void RefreshData()
    {
        PanList.Children.Clear();
        var dataDirectory = ModBedrockAddons.DataDirectory;
        LabPath.Text = dataDirectory;
        BtnOpen.IsEnabled = Directory.Exists(dataDirectory);

        IReadOnlyList<BedrockAddonEntry> entries;
        try
        {
            entries = ModBedrockAddons.Scan();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "读取基岩版附加包失败", ModBase.LogLevel.Hint);
            AddMessage(Lang.Text("Bedrock.Instance.Addons.LoadFailed"));
            return;
        }

        CardAddons.Title = Lang.Text("Bedrock.Instance.Addons.Title") + "  (" + entries.Count + ")";
        if (entries.Count == 0)
        {
            AddMessage(Lang.Text("Bedrock.Instance.Addons.Empty"));
            return;
        }

        AddGroup(BedrockAddonKind.Resource, entries.Where(entry => entry.Kind == BedrockAddonKind.Resource).ToList());
        AddGroup(BedrockAddonKind.Behavior, entries.Where(entry => entry.Kind == BedrockAddonKind.Behavior).ToList());
    }

    private void AddGroup(BedrockAddonKind kind, IReadOnlyList<BedrockAddonEntry> entries)
    {
        var heading = new TextBlock
        {
            Text = Lang.Text(kind == BedrockAddonKind.Resource
                ? "Bedrock.Instance.Addons.ResourcePacks"
                : "Bedrock.Instance.Addons.BehaviorPacks") + "  (" + entries.Count + ")",
            FontSize = 12.5d,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, PanList.Children.Count == 0 ? 4 : 16, 0, 5)
        };
        PanList.Children.Add(heading);

        if (entries.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = Lang.Text("Bedrock.Instance.Addons.EmptyGroup"),
                FontSize = 12d,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(18, 3, 0, 0)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
            PanList.Children.Add(empty);
            return;
        }

        foreach (var entry in entries)
            PanList.Children.Add(CreateRow(entry));
    }

    private SelectionRow CreateRow(BedrockAddonEntry entry)
    {
        var item = new SelectionRow
        {
            Title = entry.Name,
            Info = BuildInfo(entry),
            Type = SelectionRow.CheckType.Clickable,
            Height = 48,
            Tags = new[]
            {
                Lang.Text(entry.IsEnabled
                    ? "Bedrock.Instance.Addons.Enabled"
                    : "Bedrock.Instance.Addons.Disabled"),
                Lang.Text(entry.IsDevelopment
                    ? "Bedrock.Instance.Addons.Development"
                    : "Bedrock.Instance.Addons.Release")
            }
        };
        if (entry.IconPath is { Length: > 0 }) item.Logo = entry.IconPath;
        else item.SvgIcon = entry.Kind == BedrockAddonKind.Resource ? "lucide/image" : "lucide/braces";
        item.Click += (_, _) => OpenFolder(entry.Directory);

        var toggle = new SymbioIconButton
        {
            SvgIcon = entry.IsEnabled ? "lucide/circle-minus" : "lucide/circle-check",
            ToolTip = Lang.Text(entry.IsEnabled
                ? "Bedrock.Instance.Addons.Disable"
                : "Bedrock.Instance.Addons.Enable")
        };
        ToolTipService.SetPlacement(toggle, PlacementMode.Center);
        toggle.Click += (_, _) => ToggleAddon(entry);

        var open = new SymbioIconButton
        {
            SvgIcon = "lucide/folder-open",
            ToolTip = Lang.Text("Common.Action.OpenFolder")
        };
        ToolTipService.SetPlacement(open, PlacementMode.Center);
        open.Click += (_, _) => OpenFolder(entry.Directory);

        var delete = new SymbioIconButton
        {
            SvgIcon = "lucide/trash-2",
            Theme = SymbioIconButton.Themes.Red,
            ToolTip = Lang.Text("Common.Action.Delete")
        };
        ToolTipService.SetPlacement(delete, PlacementMode.Center);
        delete.Click += (_, _) => DeleteAddon(entry);
        item.Buttons = new[] { toggle, open, delete };
        return item;
    }

    private string BuildInfo(BedrockAddonEntry entry)
    {
        var parts = new List<string>();
        if (entry.Version.Length > 0)
            parts.Add(Lang.Text("Bedrock.Instance.Files.PluginVersion", entry.Version));
        parts.Add(FormatSize(entry.Size));
        if (!entry.IsEnabled) parts.Add(Lang.Text("Bedrock.Instance.Addons.DescriptionHidden"));
        return string.Join(" · ", parts);
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024L * 1024) return $"{bytes / 1024d:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024):0.#} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
    }

    private void AddMessage(string text)
    {
        var message = new TextBlock
        {
            Text = text,
            FontSize = 12.5d,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        message.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        PanList.Children.Add(message);
    }

    private void ToggleAddon(BedrockAddonEntry entry)
    {
        if (ModBedrockIsolation.IsAnyGameRunning())
        {
            HintService.Hint(Lang.Text("Bedrock.Instance.Addons.GameRunning"), HintType.Error);
            return;
        }

        try
        {
            ModBedrockAddons.SetEnabled(entry, !entry.IsEnabled);
            HintService.Hint(Lang.Text(entry.IsEnabled
                ? "Bedrock.Instance.Addons.DisabledHint"
                : "Bedrock.Instance.Addons.EnabledHint", entry.Name), HintType.Success);
            RefreshData();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"切换基岩版附加包状态失败：{entry.Directory}", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.Instance.Addons.OperationFailed", entry.Name), HintType.Error);
        }
    }

    private void DeleteAddon(BedrockAddonEntry entry)
    {
        if (ModBedrockIsolation.IsAnyGameRunning())
        {
            HintService.Hint(Lang.Text("Bedrock.Instance.Addons.GameRunning"), HintType.Error);
            return;
        }

        if (ModMain.MyMsgBox(Lang.Text("Bedrock.Instance.Addons.DeleteConfirm", entry.Name),
                Lang.Text("Bedrock.Instance.Addons.DeleteTitle"),
                Lang.Text("Common.Action.Delete"), Lang.Text("Common.Action.Cancel"), isWarn: true) != 1)
            return;

        try
        {
            ModBedrockAddons.Delete(entry);
            HintService.Hint(Lang.Text("Bedrock.Instance.Addons.Deleted", entry.Name), HintType.Success);
            RefreshData();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"删除基岩版附加包失败：{entry.Directory}", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.Instance.Addons.OperationFailed", entry.Name), HintType.Error);
        }
    }

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        if (ModBedrockIsolation.IsAnyGameRunning())
        {
            HintService.Hint(Lang.Text("Bedrock.Instance.Addons.GameRunning"), HintType.Error);
            return;
        }

        var files = SystemDialogs.SelectFiles(
            Lang.Text("Bedrock.Instance.Addons.ImportFilter"),
            Lang.Text("Bedrock.Instance.Addons.ImportTitle"));
        if (files.Length == 0) return;

        BtnImport.IsEnabled = false;
        BtnRefresh.IsEnabled = false;
        BtnOpen.IsEnabled = false;
        try
        {
            BedrockAddonImportService.Import(files, RefreshData);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "导入基岩版附加包失败", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.Instance.Addons.ImportFailed"), HintType.Error);
        }
        finally
        {
            BtnImport.IsEnabled = true;
            BtnRefresh.IsEnabled = true;
            RefreshData();
        }
    }

    private static void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 打开附加包文件夹失败：{ex.Message}", ModBase.LogLevel.Feedback);
        }
    }
}
