using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PCL.Core.App;
using PCL.Core.App.Localization;

namespace PCL;

public partial class BedrockModsView : IRefreshable
{
    public BedrockModsView()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshData();
        BtnRefresh.Click += (_, _) => RefreshData();
        BtnOpen.Click += (_, _) => OpenFolder(CurrentDirectory);
    }

    public void Refresh() => RefreshData();

    private static string CurrentDirectory
    {
        get
        {
            var version = Config.Launch.BedrockSelectedVersion;
            if (string.IsNullOrWhiteSpace(version)) return "";
            return ModBedrockInstance.GetInstanceFolder(ModBedrockInstance.VersionsDirectory, version);
        }
    }

    public void RefreshData()
    {
        PanList.Children.Clear();
        var root = CurrentDirectory;
        LabPath.Text = root;
        BtnOpen.IsEnabled = Directory.Exists(root);
        if (!Directory.Exists(root))
        {
            AddMessage(Lang.Text("Bedrock.Instance.None"));
            return;
        }

        var mods = ModBedrockManagedMods.Scan(root);
        CardMods.Title = Lang.Text("Bedrock.Instance.Mods.Title") + "  (" + mods.Count + ")";
        if (mods.Count == 0)
        {
            AddMessage(Lang.Text("Bedrock.Instance.Mods.Empty"));
            return;
        }

        foreach (var mod in mods)
            PanList.Children.Add(CreateRow(mod));
    }

    private SelectionRow CreateRow(BedrockManagedMod mod)
    {
        var row = new SelectionRow
        {
            Title = mod.Name,
            Info = BuildInfo(mod),
            SvgIcon = mod.Kind == BedrockManagedModKind.DllFile ? "lucide/package" : "lucide/puzzle",
            Type = SelectionRow.CheckType.Clickable,
            Height = 46
        };
        row.Click += (_, _) => OpenFolder(mod.Path);

        var toggle = new SymbioIconButton
        {
            SvgIcon = mod.IsEnabled ? "lucide/circle-minus" : "lucide/circle-check",
            ToolTip = Lang.Text(mod.IsRequired
                ? "Bedrock.Instance.Mods.Required"
                : mod.IsEnabled
                    ? "Bedrock.Instance.Mods.Disable"
                    : "Bedrock.Instance.Mods.Enable"),
            IsEnabled = !mod.IsRequired
        };
        ToolTipService.SetPlacement(toggle, PlacementMode.Center);
        toggle.Click += (_, _) => Toggle(mod);

        var open = new SymbioIconButton
        {
            SvgIcon = "lucide/folder-open",
            ToolTip = Lang.Text("Common.Action.OpenFolder")
        };
        ToolTipService.SetPlacement(open, PlacementMode.Center);
        open.Click += (_, _) => OpenFolder(mod.Path);

        row.Buttons = new[] { toggle, open };
        return row;
    }

    private static string BuildInfo(BedrockManagedMod mod)
    {
        var parts = new List<string>
        {
            Lang.Text(mod.IsEnabled ? "Bedrock.Instance.Mods.Enabled" : "Bedrock.Instance.Mods.Disabled"),
            FormatSize(mod.Size)
        };
        if (mod.RootName == ModBedrockMods.PreloadFolderName)
            parts.Add(Lang.Text("Bedrock.Instance.Mods.Preload"));
        if (mod.PackageId is { Length: > 0 })
            parts.Add(mod.PackageId);
        if (mod.IsRequired)
            parts.Add(Lang.Text("Bedrock.Instance.Mods.Required"));
        return string.Join(" · ", parts);
    }

    private static string FormatSize(long bytes) => bytes < 1024 * 1024
        ? $"{bytes / 1024d:0.#} KB"
        : $"{bytes / (1024d * 1024):0.#} MB";

    private void Toggle(BedrockManagedMod mod)
    {
        if (mod.IsRequired)
        {
            HintService.Hint(Lang.Text("Bedrock.Instance.Mods.RequiredHint", mod.Name), HintType.Warning);
            return;
        }
        if (ModBedrockIsolation.IsAnyGameRunning())
        {
            HintService.Hint(Lang.Text("Bedrock.Instance.Mods.GameRunning"), HintType.Error);
            return;
        }
        try
        {
            ModBedrockManagedMods.SetEnabled(mod, !mod.IsEnabled);
            HintService.Hint(Lang.Text(mod.IsEnabled
                ? "Bedrock.Instance.Mods.DisabledHint"
                : "Bedrock.Instance.Mods.EnabledHint", mod.Name), HintType.Success);
            RefreshData();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"切换基岩版模组状态失败：{mod.Name}", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.Instance.Mods.OperationFailed", mod.Name), HintType.Error);
        }
    }

    private void AddMessage(string text)
    {
        var message = new TextBlock { Text = text, FontSize = 12.5d, TextWrapping = TextWrapping.Wrap };
        message.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        PanList.Children.Add(message);
    }

    private static void OpenFolder(string path)
    {
        if (File.Exists(path)) path = Path.GetDirectoryName(path) ?? "";
        if (!Directory.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { ModBase.Log(ex, "打开基岩版模组目录失败", ModBase.LogLevel.Feedback); }
    }
}
