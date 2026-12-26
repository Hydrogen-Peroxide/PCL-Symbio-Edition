using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCL.Core.App;
using PCL.Core.App.Localization;
using SvgIconControl = PCL.Core.UI.Controls.SvgIcon.SvgIcon;

namespace PCL;

/// <summary>
///     百宝箱的投影页：布局与存档管理一致（实例卡片 + 搜索 + 快捷操作 + 卡片列表），
///     点击条目在页面内全屏预览。
/// </summary>
public partial class SchematicLibraryView
{
    private readonly List<McInstance> _instances = [];
    private SelectionRow? _checkedInstanceItem;

    /// <summary>一行投影的元数据。扫描时一次性取好大小与时间，渲染时不再逐个打盘。</summary>
    private sealed record SchematicEntry(string Path, long Length, DateTime Modified, string Relative);

    /// <summary>文件夹行的元数据。当前层级的子文件夹，进入后继续浏览。</summary>
    private sealed record FolderEntry(string Path, string Name, int SchematicCount, int FolderCount);

    /// <summary>拖拽投影时携带的数据，避免把 WPF 默认的文件路径拖拽与本页内移动混淆。</summary>
    private sealed record SchematicDragData(SchematicEntry Entry);

    // 投影可能有上千个：首次只建少量行，滚动到底再追加，避免一次性创建大量控件导致界面假死
    private const int FirstPageRows = 80;
    private const int MoreRowsPerScroll = 80;

    private List<SchematicEntry> _all = [];
    private List<SchematicEntry> _filtered = [];
    private List<FolderEntry> _currentFolders = [];
    private List<FolderEntry> _filteredFolders = [];
    private int _renderedRows;
    private int _reloadVersion;

    private McInstance? _instance;
    private bool _initializing;

    private bool _sortByTime = true;

    /// <summary>当前浏览的文件夹。空字符串表示 schematics 根目录。</summary>
    private string _currentSubFolder = "";

    public SchematicLibraryView()
    {
        InitializeComponent();
        BtnRefresh.Click += (_, _) => Reload();
        BtnOpenFolder.Click += (_, _) => OpenFolder();
        BtnNewFolder.Click += (_, _) => CreateFolder();
        BtnGoUp.Click += (_, _) => GoUpFolder();
        BtnSort.Click += (_, _) =>
        {
            _sortByTime = !_sortByTime;
            UpdateSortButton();
            Reload();
        };
        SearchBox.TextChanged += (_, _) => ApplyFilter();
        PanBack.ScrollChanged += PanBack_ScrollChanged;
        Loaded += (_, _) => Initialize();
        Unloaded += (_, _) => ClosePreview();
        UpdateSortButton();
    }

    /// <summary>滚动接近底部时追加下一批行，避免一次创建上千个控件。</summary>
    private void PanBack_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_renderedRows >= _filtered.Count) return;
        if (e.ExtentHeight <= 0) return;
        // 距离底部不足一屏时继续追加
        if (e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - e.ViewportHeight) return;
        RenderMoreRows();
    }

    private static bool IsSchematicFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".litematic" or ".schem" or ".schematic" or ".nbt";
    }

    private string? SchematicFolder => _instance is null ? null : Path.Combine(_instance.PathIndie, "schematics");

    /// <summary>当前层的绝对路径；根目录时可能尚不存在，由调用方按需创建。</summary>
    private string CurrentFolderPath => string.IsNullOrEmpty(_currentSubFolder)
        ? SchematicFolder ?? ""
        : Path.Combine(SchematicFolder ?? "", _currentSubFolder);

    private void Initialize()
    {
        try
        {
            _initializing = true;
            _instances.Clear();
            _schematicCounts.Clear();
            var versionsPath = Path.Combine(ModFolder.mcFolderSelected ?? "", "versions");
            if (Directory.Exists(versionsPath))
                foreach (var dir in Directory.GetDirectories(versionsPath).OrderBy(Path.GetFileName))
                    _instances.Add(new McInstance(Path.GetFileName(dir)));

            var target = InstanceWorkspace.Current?.Name ?? ModInstanceList.McMcInstanceSelected?.Name ??
                         States.Game.SelectedInstance;
            // 优先当前实例；当前实例没有投影时退回第一个有投影的实例。
            // HasSchematic 用 Any() 短路且带缓存，避免每个实例都做一次全递归枚举。
            var hasSchematic = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            bool HasAny(McInstance item)
            {
                if (hasSchematic.TryGetValue(item.Name, out var cached)) return cached;
                var value = HasSchematic(item);
                hasSchematic[item.Name] = value;
                return value;
            }

            var instance = _instances.FirstOrDefault(item => item.Name == target && HasAny(item))
                           ?? _instances.FirstOrDefault(HasAny)
                           ?? _instances.FirstOrDefault(item => item.Name == target)
                           ?? _instances.FirstOrDefault();
            _initializing = false;

            if (instance is null)
            {
                UpdateVersionPicker();
                Reload();
                return;
            }

            SelectInstance(instance, false);
        }
        catch (Exception ex)
        {
            _initializing = false;
            ModBase.Log(ex, "[SchematicPage] 初始化投影页失败", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Tools.Schematic.LoadFailed", ex.Message));
        }
    }

    private void SelectInstance(McInstance instance, bool closePopup = true)
    {
        if (closePopup) PopupVersion.IsOpen = false;
        if (_instance?.Name == instance.Name && !_initializing) return;

        try
        {
            instance.Load();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[SchematicPage] 加载实例失败（{instance.Name}）", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Tools.Schematic.LoadFailed", ex.Message));
            return;
        }

        ClosePreview();
        _instance = instance;
        _currentSubFolder = "";
        UpdateVersionPicker();
        Reload();
        PlayTransition();
    }

    private void UpdateVersionPicker()
    {
        LabVersionTitle.Text = _instance?.Name ?? Lang.Text("Tools.Schematic.NoInstance");
        var folder = SchematicFolder;
        LabVersionInfo.Text = string.IsNullOrEmpty(folder) ? "" : folder;
        var logo = _instance is null ? "" : GetInstanceLogo(_instance);
        ImgVersionLogo.Address = string.IsNullOrEmpty(logo) ? ModBase.pathImage + "Blocks/Grass.png" : logo;
    }

    private static string GetInstanceLogo(McInstance instance)
    {
        try
        {
            if (string.IsNullOrEmpty(instance.Logo)) return "";
            return instance.Logo.EndsWith(@"PCL\Logo.png") ? instance.PathInstance + @"PCL\Logo.png" : instance.Logo;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>该实例下是否至少有一个投影文件；用 EnumerateFiles + Any 短路，不扫完整棵树。</summary>
    private static bool HasSchematic(McInstance instance)
    {
        try
        {
            var folder = Path.Combine(instance.PathIndie, "schematics");
            if (!Directory.Exists(folder)) return false;
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any(IsSchematicFile);
        }
        catch
        {
            return false;
        }
    }

    private readonly Dictionary<string, int> _schematicCounts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>实例的投影数量，结果缓存；实例列表变化时清空。</summary>
    private int GetSchematicCountCached(McInstance instance)
    {
        if (_schematicCounts.TryGetValue(instance.Name, out var cached)) return cached;
        var count = GetSchematicCount(instance);
        _schematicCounts[instance.Name] = count;
        return count;
    }

    private static int GetSchematicCount(McInstance instance)
    {
        try
        {
            var folder = Path.Combine(instance.PathIndie, "schematics");
            if (!Directory.Exists(folder)) return 0;
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count(IsSchematicFile);
        }
        catch
        {
            return 0;
        }
    }

    private void UpdateSortButton() =>
        BtnSort.Text = Lang.Text("Instance.Saves.SortBy",
            Lang.Text(_sortByTime ? "Instance.Saves.SortModifyTime" : "Instance.Saves.SortFileName"));

    private void ApplyFilter()
    {
        var query = SearchBox.Text.Trim();
        _filteredFolders = string.IsNullOrEmpty(query)
            ? _currentFolders
            : _currentFolders.Where(folder =>
                    folder.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
        _filtered = string.IsNullOrEmpty(query)
            ? _all
            : _all.Where(entry => Path.GetFileName(entry.Path)
                    .Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

        PanList.Children.Clear();
        _renderedRows = 0;
        RenderMoreRows();

        // 根目录标题统计整棵树的投影数；子文件夹内统计当前层文件数
        PanListBack.Title = string.IsNullOrEmpty(_currentSubFolder)
            ? Lang.Text("Tools.Schematic.Count", _all.Count + TotalSchematicCountUnder(_currentFolders))
            : Lang.Text("Tools.Schematic.Count", _filtered.Count);
        LabEmpty.Visibility = _filteredFolders.Count == 0 && _filtered.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>标题栏统计当前层可见的所有投影（含子文件夹递归计数）。</summary>
    private int TotalSchematicCountUnder(List<FolderEntry> folders) => folders.Sum(folder => folder.SchematicCount);

    /// <summary>刷新面包屑与返回按钮：仅在有子文件夹层级时显示。</summary>
    private void UpdateBreadcrumb()
    {
        var hasLayer = !string.IsNullOrEmpty(_currentSubFolder);
        PanBreadcrumb.Visibility = hasLayer ? Visibility.Visible : Visibility.Collapsed;
        LabBreadcrumb.Text = hasLayer ? _currentSubFolder.Replace('/', '\\') : "";
    }

    /// <summary>进入子文件夹；路径必须位于当前实例的 schematics 内。</summary>
    private void EnterFolder(string relative)
    {
        if (_instance is null) return;
        var root = SchematicFolder;
        if (string.IsNullOrEmpty(root)) return;
        var combined = Path.GetFullPath(Path.Combine(root, relative));
        if (!combined.StartsWith(Path.GetFullPath(root + Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase)) return;
        if (!Directory.Exists(combined)) return;

        _currentSubFolder = Path.GetRelativePath(root, combined);
        SearchBox.Text = "";
        Reload();
    }

    /// <summary>返回上一级；已在根目录时无操作。</summary>
    private void GoUpFolder()
    {
        if (string.IsNullOrEmpty(_currentSubFolder)) return;
        var root = SchematicFolder;
        if (string.IsNullOrEmpty(root)) return;
        var current = Path.GetFullPath(CurrentFolderPath);
        var rootFull = Path.GetFullPath(root + Path.DirectorySeparatorChar);
        _currentSubFolder = current.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
            ? ""
            : Path.GetRelativePath(root, Directory.GetParent(current)?.FullName ?? root);
        SearchBox.Text = "";
        Reload();
    }

    /// <summary>按批追加行；首批给一屏多，之后滚动到底再追加。</summary>
    private void RenderMoreRows()
    {
        var folders = _filteredFolders;
        var files = _filtered;

        // 文件夹排在投影前面；分层渲染避免一次建太多控件。
        if (_renderedRows < folders.Count)
        {
            var folderTarget = _renderedRows == 0
                ? Math.Min(FirstPageRows, folders.Count)
                : Math.Min(_renderedRows + MoreRowsPerScroll, folders.Count);
            for (var index = _renderedRows; index < folderTarget; index++)
                PanList.Children.Add(BuildFolderRow(folders[index]));
            _renderedRows = folderTarget;
            if (_renderedRows < folders.Count) return;
        }

        var fileStart = _renderedRows - folders.Count;
        if (fileStart >= files.Count) return;
        var target = _renderedRows == 0
            ? folders.Count + Math.Min(FirstPageRows, files.Count)
            : Math.Min(_renderedRows + MoreRowsPerScroll, folders.Count + files.Count);

        for (var index = fileStart; index < target - folders.Count; index++)
            PanList.Children.Add(BuildRow(files[index]));
        _renderedRows = target;
    }

    private void Reload()
    {
        // 目录枚举与排序放到后台线程：投影数量多时这一步会明显阻塞 UI
        var folder = SchematicFolder;
        var byTime = _sortByTime;
        var version = ++_reloadVersion;
        var subFolder = _currentSubFolder;

        _all = [];
        ApplyFilter();
        UpdateBreadcrumb();

        if (string.IsNullOrEmpty(folder)) return;
        Task.Run(() =>
        {
            var entries = ScanSchematicFolder(folder, subFolder, byTime);
            var folders = ScanSubFolders(folder, subFolder);
            ModBase.RunInUi(() =>
            {
                // 期间用户又切换了实例或点了刷新，丢弃这次结果
                if (version != _reloadVersion) return;
                _all = entries;
                _currentFolders = folders;
                ApplyFilter();
            });
        });
    }

    /// <summary>扫描当前层的子文件夹与各自包含的投影数（短路与缓存，单层不深扫）。</summary>
    private List<FolderEntry> ScanSubFolders(string root, string subFolder)
    {
        try
        {
            var scanRoot = string.IsNullOrEmpty(subFolder) ? root : Path.Combine(root, subFolder);
            if (!Directory.Exists(scanRoot)) return [];
            var result = new List<FolderEntry>();
            foreach (var dir in Directory.EnumerateDirectories(scanRoot).OrderBy(Path.GetFileName,
                         StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(dir);
                var count = CountSchematics(dir);
                var folderCount = Directory.EnumerateDirectories(dir).Count();
                result.Add(new FolderEntry(dir, name, count, folderCount));
            }
            return result;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[SchematicPage] 扫描子文件夹失败", ModBase.LogLevel.Developer);
            return [];
        }
    }

    private static int CountSchematics(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return 0;
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count(IsSchematicFile);
        }
        catch
        {
            return 0;
        }
    }

    private static List<SchematicEntry> ScanSchematicFolder(string folder, string subFolder, bool byTime)
    {
        try
        {
            var scanRoot = string.IsNullOrEmpty(subFolder)
                ? folder
                : Path.Combine(folder, subFolder);
            if (!Directory.Exists(scanRoot)) return [];
            var entries = new List<SchematicEntry>();
            foreach (var path in Directory.EnumerateFiles(scanRoot, "*", SearchOption.TopDirectoryOnly))
            {
                if (!IsSchematicFile(path)) continue;
                var info = new FileInfo(path);
                var relative = Path.GetRelativePath(folder, path);
                entries.Add(new SchematicEntry(path, info.Length, info.LastWriteTime, relative));
            }

            return byTime
                ? entries.OrderByDescending(entry => entry.Modified).ToList()
                : entries.OrderBy(entry => Path.GetFileName(entry.Path), StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[SchematicPage] 扫描投影文件夹失败", ModBase.LogLevel.Developer);
            return [];
        }
    }

    /// <summary>紧凑的投影行：图标 + 名称/信息 + 预览按钮，行距与存档列表接近。</summary>
    private Border BuildRow(SchematicEntry entry)
    {
        var path = entry.Path;
        // 拖拽会吞掉 MouseUp，用标志位防止拖拽结束时误触预览
        var suppressClick = false;
        var border = new Border
        {
            Height = 48, Margin = new Thickness(0, 1, 0, 1), CornerRadius = new CornerRadius(6),
            Cursor = Cursors.Hand, Background = new SolidColorBrush(Colors.Transparent),
            RenderTransformOrigin = new Point(0.5d, 0.5d), RenderTransform = new ScaleTransform(1d, 1d)
        };
        border.MouseEnter += (_, _) => border.SetResourceReference(Border.BackgroundProperty, "SySubtleHover");
        border.MouseLeave += (_, _) => border.SetResourceReference(Border.BackgroundProperty, "ColorBrushTransparent");
        SymbioMotion.AttachPress(border, border);
        border.MouseLeftButtonUp += (_, _) =>
        {
            if (suppressClick) return;
            OpenPreview(path);
        };
        // 拖拽投影到文件夹行完成归类
        border.MouseMove += (_, args) =>
        {
            if (args.LeftButton != MouseButtonState.Pressed) return;
            try
            {
                suppressClick = true;
                DragDrop.DoDragDrop(border, new SchematicDragData(entry), DragDropEffects.Move);
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[SchematicPage] 开始拖拽投影失败", ModBase.LogLevel.Debug);
            }
            finally
            {
                // 放开鼠标后才恢复点击，避免拖放结束时立即触发预览
                border.Dispatcher.BeginInvoke(() => suppressClick = false, DispatcherPriority.Input);
            }
        };

        var grid = new Grid { Margin = new Thickness(12, 5, 10, 5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new SvgIconControl
        {
            Icon = "lucide/box", Width = 20, Height = 20, Margin = new Thickness(2, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(SvgIconControl.IconBrushProperty, "SyAccentText");
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock
        {
            Text = Path.GetFileNameWithoutExtension(path), FontSize = 13, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "SyText");
        var info = new TextBlock
        {
            Text = $"{ModBase.GetString(entry.Length)} · {entry.Modified:g} · {entry.Relative}",
            FontSize = 10.5, Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        info.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        text.Children.Add(name);
        text.Children.Add(info);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var previewButton = new SymbioButton
        {
            Text = Lang.Text("Common.Action.Preview"), Height = 26, MinWidth = 64,
            Padding = new Thickness(10, 0, 10, 0), ColorType = SymbioButton.ColorState.Highlight,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0)
        };
        previewButton.Click += (_, _) => OpenPreview(path);
        Grid.SetColumn(previewButton, 2);
        grid.Children.Add(previewButton);

        border.Child = grid;
        return border;
    }

    /// <summary>文件夹行：图标 + 名称/统计 + 整理按钮（重命名/删除）。</summary>
    private Border BuildFolderRow(FolderEntry folder)
    {
        var border = new Border
        {
            Height = 48, Margin = new Thickness(0, 1, 0, 1), CornerRadius = new CornerRadius(6),
            Cursor = Cursors.Hand, Background = new SolidColorBrush(Colors.Transparent),
            RenderTransformOrigin = new Point(0.5d, 0.5d), RenderTransform = new ScaleTransform(1d, 1d)
        };
        border.MouseEnter += (_, _) => border.SetResourceReference(Border.BackgroundProperty, "SySubtleHover");
        border.MouseLeave += (_, _) => border.SetResourceReference(Border.BackgroundProperty, "ColorBrushTransparent");
        SymbioMotion.AttachPress(border, border);
        border.MouseLeftButtonUp += (_, _) => EnterFolder(folder.Path);
        // 文件夹行接受投影拖放，也接受文件夹自身的移动；当前仅实现投影归类
        border.AllowDrop = true;
        border.DragOver += (_, args) =>
        {
            args.Effects = args.Data.GetDataPresent(typeof(SchematicDragData))
                ? DragDropEffects.Move
                : DragDropEffects.None;
            args.Handled = true;
        };
        border.Drop += (_, args) =>
        {
            try
            {
                if (args.Data.GetData(typeof(SchematicDragData)) is SchematicDragData data)
                {
                    args.Handled = true;
                    MoveSchematic(data.Entry, folder);
                }
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[SchematicPage] 投影拖放失败", ModBase.LogLevel.Debug);
            }
        };

        var grid = new Grid { Margin = new Thickness(12, 5, 10, 5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new SvgIconControl
        {
            Icon = "lucide/folder", Width = 20, Height = 20, Margin = new Thickness(2, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(SvgIconControl.IconBrushProperty, "SyAccentText");
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock
        {
            Text = folder.Name, FontSize = 13, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "SyText");
        var info = new TextBlock
        {
            Text = Lang.Text("Tools.Schematic.Folder.Info", folder.SchematicCount, folder.FolderCount),
            FontSize = 10.5, Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        info.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        text.Children.Add(name);
        text.Children.Add(info);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        buttons.Children.Add(BuildFolderActionButton("lucide/pencil", "Common.Action.Rename",
            () => RenameFolder(folder)));
        buttons.Children.Add(BuildFolderActionButton("lucide/trash-2", "Common.Action.Delete",
            () => DeleteFolder(folder)));
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);

        border.Child = grid;
        return border;
    }

    private SymbioIconButton BuildFolderActionButton(string icon, string langKey, Action action)
    {
        var button = new SymbioIconButton { SvgIcon = icon, ToolTip = Lang.Text(langKey) };
        button.Click += (_, _) => action();
        return button;
    }

    private void OpenFolder()
    {
        var folder = SchematicFolder;
        if (string.IsNullOrEmpty(folder)) return;
        try
        {
            Directory.CreateDirectory(folder);
            ModBase.OpenExplorer(folder + @"\");
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[SchematicPage] 打开投影文件夹失败", ModBase.LogLevel.Hint);
        }
    }

    #region 文件夹整理

    /// <summary>非法的文件夹名字符；用于输入校验，避免路径穿越。</summary>
    private static readonly char[] InvalidFolderChars = Path.GetInvalidFileNameChars();

    private static bool IsValidFolderName(string? name)
    {
        return !string.IsNullOrWhiteSpace(name) && name.Length <= 96 &&
               !name.Any(character => InvalidFolderChars.Contains(character)) &&
               name is not ("." or "..");
    }

    /// <summary>在当前层新建文件夹。</summary>
    private void CreateFolder()
    {
        var current = CurrentFolderPath;
        if (string.IsNullOrEmpty(current)) return;
        var name = ModMain.MyMsgBoxInput(Lang.Text("Tools.Schematic.Folder.NewTitle"),
            hintText: Lang.Text("Tools.Schematic.Folder.NameHint"));
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!IsValidFolderName(name))
        {
            HintService.Hint(Lang.Text("Tools.Schematic.Folder.InvalidName"), HintType.Error);
            return;
        }

        var target = Path.Combine(current, name);
        if (Directory.Exists(target))
        {
            HintService.Hint(Lang.Text("Tools.Schematic.Folder.Exists", name), HintType.Error);
            return;
        }

        try
        {
            Directory.CreateDirectory(target);
            HintService.Hint(Lang.Text("Tools.Schematic.Folder.Created", name), HintType.Success);
            Reload();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[SchematicPage] 新建文件夹失败：{target}", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Tools.Schematic.Folder.CreateFailed", ex.Message));
        }
    }

    private void RenameFolder(FolderEntry folder)
    {
        var name = ModMain.MyMsgBoxInput(Lang.Text("Tools.Schematic.Folder.RenameTitle"),
            defaultInput: folder.Name, hintText: Lang.Text("Tools.Schematic.Folder.NameHint"));
        if (string.IsNullOrWhiteSpace(name) || name == folder.Name) return;
        if (!IsValidFolderName(name))
        {
            HintService.Hint(Lang.Text("Tools.Schematic.Folder.InvalidName"), HintType.Error);
            return;
        }

        var target = Path.Combine(Path.GetDirectoryName(folder.Path)!, name);
        if (Directory.Exists(target))
        {
            HintService.Hint(Lang.Text("Tools.Schematic.Folder.Exists", name), HintType.Error);
            return;
        }

        try
        {
            Directory.Move(folder.Path, target);
            // 只有当前层就在被重命名的文件夹（或其内部）时才需要修正面包屑；
            // 前缀匹配会误伤名字形如「abc / abc2」的兄弟文件夹
            var renamedRoot = Path.GetFullPath(folder.Path + Path.DirectorySeparatorChar);
            var currentFull = Path.GetFullPath(CurrentFolderPath + Path.DirectorySeparatorChar);
            if (currentFull.StartsWith(renamedRoot, StringComparison.OrdinalIgnoreCase) ||
                currentFull.Equals(renamedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                _currentSubFolder = Path.GetRelativePath(SchematicFolder!, target);
            HintService.Hint(Lang.Text("Tools.Schematic.Folder.Renamed", name), HintType.Success);
            Reload();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[SchematicPage] 重命名文件夹失败：{folder.Path}", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Tools.Schematic.Folder.RenameFailed", ex.Message));
        }
    }

    private void DeleteFolder(FolderEntry folder)
    {
        var summary = folder.SchematicCount > 0
            ? Lang.Text("Tools.Schematic.Folder.DeleteConfirmWithContent", folder.Name, folder.SchematicCount)
            : Lang.Text("Tools.Schematic.Folder.DeleteConfirm", folder.Name);
        if (ModMain.MyMsgBox(summary, Lang.Text("Tools.Schematic.Folder.DeleteTitle"),
                Lang.Text("Common.Action.Delete"), Lang.Text("Common.Action.Cancel"), isWarn: true) != 1)
            return;

        try
        {
            Directory.Delete(folder.Path, true);
            // 正在浏览的文件夹（或其内部）被删除时回到根目录，同样避免前缀误伤兄弟文件夹
            var deletedRoot = Path.GetFullPath(folder.Path + Path.DirectorySeparatorChar);
            if (Path.GetFullPath(CurrentFolderPath + Path.DirectorySeparatorChar)
                    .StartsWith(deletedRoot, StringComparison.OrdinalIgnoreCase))
                _currentSubFolder = "";
            HintService.Hint(Lang.Text("Tools.Schematic.Folder.Deleted", folder.Name), HintType.Success);
            Reload();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[SchematicPage] 删除文件夹失败：{folder.Path}", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Tools.Schematic.Folder.DeleteFailed", ex.Message));
        }
    }

    /// <summary>把投影移动到其他子文件夹；移动前确认，避免误拖丢文件。</summary>
    private void MoveSchematic(SchematicEntry entry, FolderEntry target)
    {
        var fileName = Path.GetFileName(entry.Path);
        var destination = Path.Combine(target.Path, fileName);
        if (string.Equals(Path.GetDirectoryName(entry.Path), target.Path, StringComparison.OrdinalIgnoreCase))
            return;
        if (File.Exists(destination))
        {
            HintService.Hint(Lang.Text("Tools.Schematic.Folder.MoveExists", fileName, target.Name),
                HintType.Error);
            return;
        }

        if (ModMain.MyMsgBox(Lang.Text("Tools.Schematic.Folder.MoveConfirm", fileName, target.Name),
                Lang.Text("Tools.Schematic.Folder.MoveTitle"),
                Lang.Text("Tools.Schematic.Folder.Move"), Lang.Text("Common.Action.Cancel")) != 1)
            return;

        try
        {
            File.Move(entry.Path, destination);
            HintService.Hint(Lang.Text("Tools.Schematic.Folder.Moved", fileName, target.Name), HintType.Success);
            Reload();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[SchematicPage] 移动投影失败：{entry.Path} -> {destination}", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Tools.Schematic.Folder.MoveFailed", ex.Message));
        }
    }

    #endregion

    #region 实例选择卡片

    private void PanVersionCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        BuildInstanceMenu();
        PopupVersion.IsOpen = true;
    }

    private void PanVersionCard_MouseEnter(object sender, MouseEventArgs e) =>
        SymbioMotion.Fade(VersionHover, 1);

    private void PanVersionCard_MouseLeave(object sender, MouseEventArgs e) =>
        SymbioMotion.Fade(VersionHover, 0);

    private void BuildInstanceMenu()
    {
        PanVersionList.Children.Clear();
        _checkedInstanceItem = null;
        // 投影多的实例排在前面；没有投影的实例置底并禁用。
        // 列表每次打开都会重建，因此计数缓存在字段里，避免反复递归枚举磁盘。
        var entries = _instances
            .Select(instance => (Instance: instance, Count: GetSchematicCountCached(instance)))
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Instance.Name, StringComparer.Ordinal)
            .ToList();

        foreach (var (instance, count) in entries)
        {
            var item = new SelectionRow
            {
                Height = 42,
                Type = SelectionRow.CheckType.RadioBox,
                Title = instance.Name,
                Info = Lang.Text("Tools.Schematic.VersionInfo", count),
                MinPaddingRight = 20,
                IsEnabled = count > 0
            };
            item.SvgIcon = "";
            var logo = GetInstanceLogo(instance);
            item.Logo = string.IsNullOrEmpty(logo) ? ModBase.pathImage + "Blocks/Grass.png" : logo;
            if (count == 0)
            {
                item.Opacity = 0.4d;
                item.isMouseOverAnimationEnabled = false;
                item.Cursor = Cursors.No;
            }

            item.SetChecked(instance.Name == _instance?.Name, false, false);
            if (item.Checked) _checkedInstanceItem = item;
            item.Check += (_, _) =>
            {
                if (count > 0) SelectInstance(instance);
            };
            PanVersionList.Children.Add(item);
        }
    }

    private void PopupVersion_Opened(object sender, EventArgs e)
    {
        AnimateVersionChevron(270d);
        UiAnim.RunOnce(PanVersionPopup,
            () => SymbioMotion.EnterDepth(PanVersionPopup, 8, .97, SymbioMotion.Pop));
        Dispatcher.BeginInvoke(new Action(() => _checkedInstanceItem?.BringIntoView()),
            DispatcherPriority.Background);
    }

    private void PopupVersion_Closed(object sender, EventArgs e) => AnimateVersionChevron(90d);

    private void AnimateVersionChevron(double angle)
    {
        SymbioMotion.SpringRotate(IconVersionChevron, angle);
    }

    /// <summary>切换实例时给卡片与列表做一段平滑过渡。</summary>
    private void PlayTransition()
    {
        SymbioMotion.EnterDepth(PanVersionCard, 0, .97);
        SymbioMotion.EnterDepth(PanContent, 10, .98);
    }

    #endregion

    #region 预览

    private async void OpenPreview(string path)
    {
        if (_instance is null || PanPreview.Visibility == Visibility.Visible) return;
        PanBack.Visibility = Visibility.Collapsed;
        PanPreview.Visibility = Visibility.Visible;
        await SchematicPreviewView.ShowAsync(PanPreview, path, _instance, ClosePreview);
    }

    private void ClosePreview()
    {
        PanPreview.Children.Clear();
        PanPreview.Visibility = Visibility.Collapsed;
        PanBack.Visibility = Visibility.Visible;
    }

    #endregion
}
