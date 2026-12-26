using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PCL.Core.App;
using PCL.Core.App.Localization;

namespace PCL;

public partial class BedrockInstanceFilesView : IRefreshable
{
    /// <summary>0 = 模组管理，1 = 截图，2 = 服务器。</summary>
    public int Mode { get; set; }

    public BedrockInstanceFilesView()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshData();
        BtnRefresh.Click += (_, _) => RefreshData();
        BtnOpen.Click += (_, _) => OpenFolder(TargetDirectory);
    }

    public void Refresh() => RefreshData();

    private sealed record FileEntry(
        string Path,
        string Title,
        string Info,
        string Icon,
        BedrockManagedMod? Mod = null);

    private static string? VersionId
    {
        get
        {
            var version = Config.Launch.BedrockSelectedVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
    }

    private static string InstanceDirectory
    {
        get
        {
            var version = VersionId;
            return version is null
                ? ""
                : ModBedrockInstance.GetInstanceFolder(ModBedrockInstance.VersionsDirectory, version);
        }
    }

    private string TargetDirectory
    {
        get
        {
            var root = InstanceDirectory;
            if (root.Length == 0) return "";
            return Mode switch
            {
                1 => FirstExisting(Path.Combine(root, "Screenshots"), Path.Combine(root, "screenshots"),
                    Path.Combine(root, "..", "Screenshots")),
                _ => root
            };
        }
    }

    private static string FirstExisting(params string[] paths)
    {
        foreach (var path in paths)
            if (Directory.Exists(path))
                return Path.GetFullPath(path);
        return paths.Length > 0 ? Path.GetFullPath(paths[0]) : "";
    }

    public void RefreshData()
    {
        PanList.Children.Clear();
        var root = InstanceDirectory;
        if (root.Length == 0)
        {
            LabPath.Text = Lang.Text("Bedrock.Instance.None");
            BtnOpen.IsEnabled = false;
            return;
        }

        var target = TargetDirectory;
        LabPath.Text = "📁 " + target;
        BtnOpen.IsEnabled = Directory.Exists(target);

        var entries = new List<FileEntry>();
        try
        {
            switch (Mode)
            {
                case 0:
                    AddLoaderEntries(entries, root);

                    foreach (var dir in new[]
                             {
                                 "behavior_packs", "resource_packs", "development_behavior_packs",
                                 "development_resource_packs", "skin_packs", "world_templates"
                             })
                    {
                        var path = Path.Combine(root, dir);
                        if (Directory.Exists(path))
                        entries.Add(new(path, dir, DirInfo(path), "lucide/puzzle"));
                    }

                    foreach (var file in SafeFiles(root))
                    {
                        var ext = Path.GetExtension(file).ToLowerInvariant();
                        if (ext is ".mcpack" or ".mcaddon" or ".mcworld" or ".mctemplate")
                        entries.Add(new(file, Path.GetFileNameWithoutExtension(file), ext, "lucide/package"));
                    }

                    break;
                case 1:
                    foreach (var file in SafeFiles(target))
                    {
                        var ext = Path.GetExtension(file).ToLowerInvariant();
                        if (ext is ".png" or ".jpg" or ".jpeg")
                            entries.Add(new(file, Path.GetFileName(file), FileInfo(file), "lucide/image"));
                    }

                    break;
                default:
                    var servers = Path.Combine(root, "external_servers.txt");
                    if (!File.Exists(servers))
                        servers = Path.Combine(root, "..", "external_servers.txt");
                    if (File.Exists(servers))
                    {
                        foreach (var line in File.ReadAllLines(servers))
                        {
                            var text = line.Trim();
                            if (text.Length == 0 || text.StartsWith("#")) continue;
                            var parts = text.Split('|');
                            var name = parts.Length > 0 ? parts[0] : text;
                            var address = parts.Length > 1
                                ? parts[1] + (parts.Length > 2 ? ":" + parts[2] : "")
                                : "";
                            entries.Add(new(servers, name, address, "lucide/server"));
                        }
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 读取列表失败：{ex.Message}", ModBase.LogLevel.Debug);
        }

        CardFiles.Title = Lang.Text(Mode switch
        {
            0 => "Instance.Left.Mod",
            1 => "Instance.Left.Screenshots",
            _ => "Instance.Left.Servers"
        }) + "  (" + entries.Count + ")";

        if (entries.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = Lang.Text(Mode switch
                {
                    0 => "Bedrock.Instance.Files.EmptyMods",
                    1 => "Bedrock.Instance.Files.EmptyScreenshots",
                    _ => "Bedrock.Instance.Files.EmptyServers"
                }),
                FontSize = 12.5d,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
            PanList.Children.Add(empty);
            return;
        }

        foreach (var entry in entries)
        {
            var item = CreateRow(entry);
            PanList.Children.Add(item);
        }
    }

    private SelectionRow CreateRow(FileEntry entry)
    {
        {
            var item = new SelectionRow
            {
                Title = entry.Title,
                Info = entry.Info,
                SvgIcon = entry.Icon,
                Type = SelectionRow.CheckType.Clickable,
                Height = 44
            };
            var path = entry.Path;
            item.Click += (_, _) =>
            {
                if (Directory.Exists(path)) OpenFolder(path);
                else if (File.Exists(path)) OpenFolder(Path.GetDirectoryName(path) ?? "");
            };

            if (entry.Mod is not null && !entry.Mod.IsRequired)
                item.Buttons = new[] { CreateToggleButton(entry.Mod), CreateOpenButton(entry.Mod.Path) };
            else if (entry.Mod is not null)
                item.Buttons = new[] { CreateOpenButton(entry.Mod.Path) };

            return item;
        }
    }

    private SymbioIconButton CreateToggleButton(BedrockManagedMod mod)
    {
        var button = new SymbioIconButton
        {
            SvgIcon = mod.IsEnabled ? "lucide/circle-minus" : "lucide/circle-check",
            ToolTip = Lang.Text(mod.IsEnabled
                ? "Bedrock.Instance.Mods.Disable"
                : "Bedrock.Instance.Mods.Enable")
        };
        ToolTipService.SetPlacement(button, PlacementMode.Center);
        button.Click += (_, _) => ToggleManagedMod(mod);
        return button;
    }

    private SymbioIconButton CreateOpenButton(string path)
    {
        var button = new SymbioIconButton
        {
            SvgIcon = "lucide/folder-open",
            ToolTip = Lang.Text("Common.Action.OpenFolder")
        };
        ToolTipService.SetPlacement(button, PlacementMode.Center);
        button.Click += (_, _) => OpenFolder(path);
        return button;
    }

    private void ToggleManagedMod(BedrockManagedMod mod)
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
            ModBase.Log(ex, $"切换基岩版插件状态失败：{mod.Path}", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.Instance.Mods.OperationFailed", mod.Name), HintType.Error);
        }
    }

    private static IEnumerable<string> SafeFiles(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetFiles(path) : [];
        }
        catch
        {
            return [];
        }
    }

    private static string[] SafeDirectories(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    ///     列出加载器相关的内容：mods / plugins / preload 三个目录，以及各自下一层的文件夹与 DLL。
    ///     DLL 模组（LeviLamina 本体和 lip 装的插件）就放在这些目录里，
    ///     只扫附加包目录的话这一页会一直是空的。
    /// </summary>
    private static void AddLoaderEntries(List<FileEntry> entries,
        string root)
    {
        foreach (var name in new[] { "mods", "plugins", "preload" })
        {
            var directory = Path.Combine(root, name);
            if (!Directory.Exists(directory)) continue;

            var managed = ModBedrockManagedMods.Scan(root)
                .Where(mod => mod.RootName == name)
                .ToList();
            var activeCount = managed.Count(mod => mod.IsEnabled);
            var disabledCount = managed.Count(mod => !mod.IsEnabled);

            entries.Add(new(directory, name,
                Lang.Text("Bedrock.Instance.Files.ModsSummary", activeCount, disabledCount),
                "lucide/puzzle"));

            foreach (var mod in managed)
                entries.Add(new(mod.Path, mod.Name, BuildManagedInfo(mod),
                    mod.Kind == BedrockManagedModKind.DllFile ? "lucide/package" : "lucide/puzzle", mod));
        }
    }

    private static string BuildManagedInfo(BedrockManagedMod mod)
    {
        var parts = new List<string>();
        if (mod.Version is { Length: > 0 })
            parts.Add(Lang.Text("Bedrock.Instance.Files.PluginVersion", mod.Version));
        if (mod.PackageId is { Length: > 0 })
            parts.Add(mod.PackageId);
        parts.Add(FormatSize(mod.Size));
        if (mod.IsRequired)
            parts.Add(Lang.Text("Bedrock.Instance.Mods.Required"));
        else if (!mod.IsEnabled)
            parts.Add(Lang.Text("Bedrock.Instance.Mods.Disabled"));
        return string.Join(" · ", parts);
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024L * 1024) return $"{bytes / 1024d:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024):0.#} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
    }

    private static string DirInfo(string path)
    {
        try
        {
            return Lang.Text("Bedrock.Instance.Files.Count", Directory.GetFileSystemEntries(path).Length);
        }
        catch
        {
            return "";
        }
    }

    private static string FileInfo(string path)
    {
        try
        {
            return new FileInfo(path).Length / 1024 + " KB";
        }
        catch
        {
            return "";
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
