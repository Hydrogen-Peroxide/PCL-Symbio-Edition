using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PCL.Core.App;
using PCL.Core.App.Localization;

namespace PCL;

public partial class PageBedrockInstanceSaves : IRefreshable
{
    public PageBedrockInstanceSaves()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshData();
        BtnOpenSaves.Click += (_, _) => OpenFolder(SavesDirectory);
        BtnRefresh.Click += (_, _) => RefreshData();
        BtnBackupWorld.Click += (_, _) => BackupWorld();
        BtnRestoreBackup.Click += (_, _) => RestoreBackup();
    }

    public void Refresh()
    {
        RefreshData();
    }

    private static string? VersionId
    {
        get
        {
            var version = Config.Launch.BedrockSelectedVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
    }

    private static string SavesDirectory
    {
        get
        {
            var version = VersionId;
            if (version is null) return "";
            var root = ModBedrockInstance.GetInstanceFolder(ModBedrockInstance.VersionsDirectory, version);
            var nested = Path.Combine(root, "minecraftWorlds");
            return Directory.Exists(nested) ? nested : Path.Combine(root, "data", "minecraftWorlds");
        }
    }

    public void RefreshData()
    {
        PanWorlds.Children.Clear();
        var path = SavesDirectory;
        LabSavesPath.Text = path.Length == 0 ? "" : "📁 " + path;
        BtnOpenSaves.IsEnabled = path.Length > 0 && Directory.Exists(path);

        var worlds = new List<string>();
        try
        {
            if (path.Length > 0 && Directory.Exists(path)) worlds.AddRange(Directory.GetDirectories(path));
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
            empty.SetResourceReference(TextBlock.ForegroundProperty, "ColorBrushGray3");
            PanWorlds.Children.Add(empty);
            return;
        }

        foreach (var world in worlds)
        {
            var folder = Path.GetFileName(world);
            var item = new MyListItem
            {
                Title = ReadWorldName(world) ?? folder,
                Info = folder,
                SvgIcon = "lucide/globe",
                Type = MyListItem.CheckType.Clickable,
                Height = 44
            };
            var target = world;
            item.Click += (_, _) => OpenFolder(target);
            PanWorlds.Children.Add(item);
        }
    }

    private static string? ReadWorldName(string folder)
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

    /// <summary>当前实例的游戏根目录（快照存放在它的 .pcl-backups 下）。</summary>
    private static string? GameDirectory
    {
        get
        {
            var version = VersionId;
            if (version is null) return null;
            var root = ModBedrockInstance.GetInstanceFolder(ModBedrockInstance.VersionsDirectory, version);
            return Directory.Exists(root) ? root : null;
        }
    }

    private void BackupWorld()
    {
        var root = GameDirectory;
        if (string.IsNullOrWhiteSpace(root)) return;
        var worlds = SafeWorlds();
        if (worlds.Count == 0)
        {
            HintService.Hint(Lang.Text("Bedrock.World.BackupEmpty"), HintType.Warning);
            return;
        }

        var selections = worlds.Select((world, index) => (IMyRadio)new MyListItem
        {
            Title = ReadWorldName(world) ?? Path.GetFileName(world),
            Info = Path.GetFileName(world),
            Type = MyListItem.CheckType.RadioBox,
            Tag = index
        }).ToList();
        var selected = ModMain.MyMsgBoxSelect(selections, Lang.Text("Bedrock.World.Backup"),
            button2: Lang.Text("Common.Action.Cancel"));
        if (selected is null || selected.Value < 0 || selected.Value >= worlds.Count) return;
        var path = worlds[selected.Value];
        try
        {
            ModBedrockWorldSnapshots.Backup(path, root, ReadWorldName(path) ?? Path.GetFileName(path));
            HintService.Hint(Lang.Text("Bedrock.World.BackupSuccess", Path.GetFileName(path)), HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"备份基岩版世界失败：{path}", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.World.BackupFailed", ex.Message), HintType.Error);
        }
    }

    /// <summary>选择一个快照恢复；恢复前当前存档会自动再备份一次（模块内置逻辑）。</summary>
    private void RestoreBackup()
    {
        var root = GameDirectory;
        if (string.IsNullOrWhiteSpace(root)) return;
        var backups = ModBedrockWorldSnapshots.List(root);
        if (backups.Count == 0)
        {
            HintService.Hint(Lang.Text("Bedrock.World.BackupEmpty"), HintType.Warning);
            return;
        }

        var selections = backups.Select((backup, index) => (IMyRadio)new MyListItem
        {
            Title = backup.Name,
            Info = backup.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            Type = MyListItem.CheckType.RadioBox,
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

    private List<string> SafeWorlds()
    {
        try
        {
            var path = SavesDirectory;
            return path.Length > 0 && Directory.Exists(path) ? Directory.GetDirectories(path).ToList() : [];
        }
        catch
        {
            return [];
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
