using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PCL.Core.App.Localization;

namespace PCL;

public partial class BedrockWorldsView : IRefreshable
{
    public BedrockWorldsView()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshData();
        BtnOpenSaves.Click += (_, _) => OpenFolder(SavesDirectory);
        BtnRefresh.Click += (_, _) => RefreshData();
        BtnRestore.Click += (_, _) => RestoreBackup();
    }

    public void Refresh()
    {
        RefreshData();
    }

    private static string SavesDirectory => Path.Combine(CurrentDirectory, "minecraftWorlds");

    public void RefreshData()
    {
        PanWorlds.Children.Clear();
        PanSnapshots.Children.Clear();
        var path = SavesDirectory;
        LabSavesPath.Text = path.Length == 0 ? "" : "📁 " + path;
        BtnOpenSaves.IsEnabled = path.Length > 0 && Directory.Exists(path);

        var worlds = new List<string>();
        try
        {
            worlds.AddRange(ModBedrockAddons.FindWorldFolders());
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 读取存档失败：{ex.Message}", ModBase.LogLevel.Debug);
        }

        CardSaves.Title = Lang.Text("Bedrock.Instance.Saves.Title") + "  (" + worlds.Count + ")";
        if (worlds.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = Lang.Text("Bedrock.Instance.Saves.Empty"),
                FontSize = 12.5d,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
            PanWorlds.Children.Add(empty);
        }
        else foreach (var world in worlds)
        {
            var folder = Path.GetFileName(world);
            var item = new SelectionRow
            {
                Title = ReadWorldName(world) ?? folder,
                Info = folder,
                SvgIcon = "lucide/globe",
                Type = SelectionRow.CheckType.Clickable,
                Height = 44
            };
            var target = world;
            item.Click += (_, _) => OpenFolder(target);

            var backup = new SymbioIconButton
            {
                SvgIcon = "lucide/download",
                ToolTip = Lang.Text("Bedrock.World.Backup")
            };
            backup.Click += (_, _) => BackupWorld(target, item.Title);
            PanWorlds.Children.Add(item);
            item.Buttons = new[] { backup };
        }

        var currentRoot = ModBedrockAddons.DataDirectory;
        if (currentRoot.Length == 0) return;
        foreach (var snapshot in ModBedrockWorldSnapshots.List(currentRoot))
        {
            var row = new SelectionRow
            {
                Title = snapshot.Name,
                Info = snapshot.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss") + " · " + FormatSize(snapshot.Size),
                SvgIcon = "lucide/archive-restore",
                Type = SelectionRow.CheckType.Clickable,
                Height = 44
            };
            var current = snapshot;
            row.Click += (_, _) => RestoreSnapshot(current);
            PanSnapshots.Children.Add(row);
        }
        if (PanSnapshots.Children.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = Lang.Text("Bedrock.World.BackupEmpty"),
                FontSize = 12.5d,
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
            PanSnapshots.Children.Add(empty);
        }
    }

    private void BackupWorld(string path, string name)
    {
        try
        {
            var root = ModBedrockAddons.DataDirectory;
            if (string.IsNullOrWhiteSpace(root)) return;
            ModBedrockWorldSnapshots.Backup(path, root, name);
            HintService.Hint(Lang.Text("Bedrock.World.BackupSuccess", name), HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"备份基岩版世界失败：{path}", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.World.BackupFailed", ex.Message), HintType.Error);
        }
    }

    private void RestoreBackup()
    {
        var root = ModBedrockAddons.DataDirectory;
        if (string.IsNullOrWhiteSpace(root)) return;
        var backups = ModBedrockWorldSnapshots.List(root);
        if (backups.Count == 0)
        {
            HintService.Hint(Lang.Text("Bedrock.World.BackupEmpty"), HintType.Warning);
            return;
        }

        var selections = backups.Select((backup, index) => (IMyRadio)new SelectionRow
        {
            Title = backup.Name,
            Info = backup.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            Type = SelectionRow.CheckType.RadioBox,
            Tag = index
        }).ToList();
        var selected = ModMain.MyMsgBoxSelect(selections, Lang.Text("Bedrock.World.Restore"),
            button2: Lang.Text("Common.Action.Cancel"));
        if (selected is null || selected.Value < 0 || selected.Value >= backups.Count) return;
        var snapshot = backups[selected.Value];
        if (ModMain.MyMsgBox(Lang.Text("Bedrock.World.RestoreConfirm", snapshot.Name),
                Lang.Text("Bedrock.World.RestoreTitle"), Lang.Text("Common.Action.Continue"),
                Lang.Text("Common.Action.Cancel"), isWarn: true) != 1) return;
        try
        {
            ModBedrockWorldSnapshots.Restore(snapshot, SavesDirectory, root);
            HintService.Hint(Lang.Text("Bedrock.World.Restored", snapshot.Name), HintType.Success);
            RefreshData();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"恢复基岩版世界失败：{snapshot.ArchivePath}", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.World.RestoreFailed", ex.Message), HintType.Error);
        }
    }

    private void RestoreSnapshot(BedrockWorldSnapshot snapshot)
    {
        if (ModMain.MyMsgBox(Lang.Text("Bedrock.World.RestoreConfirm", snapshot.Name),
                Lang.Text("Bedrock.World.RestoreTitle"), Lang.Text("Common.Action.Continue"),
                Lang.Text("Common.Action.Cancel"), isWarn: true) != 1) return;
        try
        {
            ModBedrockWorldSnapshots.Restore(snapshot, SavesDirectory, ModBedrockAddons.DataDirectory);
            HintService.Hint(Lang.Text("Bedrock.World.Restored", snapshot.Name), HintType.Success);
            RefreshData();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"恢复基岩版世界失败：{snapshot.ArchivePath}", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.World.RestoreFailed", ex.Message), HintType.Error);
        }
    }

    private static string FormatSize(long bytes) => bytes < 1024 * 1024
        ? $"{bytes / 1024d:0.#} KB"
        : $"{bytes / (1024d * 1024):0.#} MB";

    private static string CurrentDirectory => ModBedrockAddons.WorldDataDirectory;

    internal static string? ReadWorldName(string folder)
    {
        try
        {
            var file = Path.Combine(folder, "levelname.txt");
            if (!File.Exists(file)) return null;
            var name = File.ReadAllText(file).Trim();
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch
        {
            return null;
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
            ModBase.Log($"[Bedrock] 打开文件夹失败：{ex.Message}", ModBase.LogLevel.Feedback);
        }
    }
}
