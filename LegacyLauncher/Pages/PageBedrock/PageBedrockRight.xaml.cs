using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.UI;
using PCL.Network;
using PCL.Network.Loaders;
using SvgIconControl = PCL.Core.UI.Controls.SvgIcon.SvgIcon;

namespace PCL;

public partial class PageBedrockRight
{
    private bool isLoad;
    private readonly HashSet<string> _downloadingVersions = [];
    private readonly HashSet<string> _installingVersions = [];
    private bool _preparingModpack;
    private readonly HashSet<string> _localVersionIds = [];
    private readonly Dictionary<string, MyIconButton> _versionButtons = [];
    private readonly Dictionary<string, bool> _versionAvailable = [];
    private readonly Dictionary<string, string> _versionBuildTypes = [];
    private JsonArray? _versionCache;
    private string _versionFilter = "all";

    // 当前已注册（正在使用）的本地版本。UWP 包的 PFN 固定，同一时刻只能注册一个版本，
    // 因此“共存”体现为每个版本各占一个解压目录，启动时按目录切换注册。
    private string? _registeredVersionId;
    private bool _switchingVersion;

    // 状态行当前展示「点击复制安装路径」时，保存可复制的路径；其它状态文案下为 null
    private string? _detailCopyPath;

    // 启动进度：实际阶段进度 + 100ms 平滑显示（与 Java 版启动页一致）
    private readonly DispatcherTimer _launchProgressTimer;
    private double _launchActualProgress;
    private double _launchShownProgress;
    private bool _launching;
    private int _launchGeneration;

    private static string BedrockVersionsDir => ModBedrockInstance.VersionsDirectory;

    public PageBedrockRight()
    {
        InitializeComponent();
        FilterAll.Check += (_, _) =>
        {
            _versionFilter = "all";
            ApplyVersionFilter();
        };
        FilterUwp.Check += (_, _) =>
        {
            _versionFilter = "uwp";
            ApplyVersionFilter();
        };
        FilterGdk.Check += (_, _) =>
        {
            _versionFilter = "gdk";
            ApplyVersionFilter();
        };
        SearchBox.TextChanged += (_, _) => ApplyVersionFilter();
        _launchProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _launchProgressTimer.Tick += LaunchProgressTimer_Tick;
        // 状态文案会被启动、安装等流程频繁改写，统一在这里同步“路径可复制”的提示与悬停内容
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))
            .AddValueChanged(LabDetail, (_, _) => UpdateDetailCopyState());
        Loaded += PageBedrockRight_Loaded;
    }

    /// <summary>状态行是否为「点击复制安装路径」，据此决定鼠标指针与悬停显示的路径。</summary>
    private void UpdateDetailCopyState()
    {
        var isPathHint = LabDetail.Text == Lang.Text("Bedrock.Status.CopyPathHint");
        _detailCopyPath = isPathHint ? BedrockInstallPath : null;
        LabDetail.ToolTip = string.IsNullOrEmpty(_detailCopyPath) ? null : _detailCopyPath;
        LabDetail.Cursor = string.IsNullOrEmpty(_detailCopyPath) ? null : Cursors.Hand;
    }

    private void LabDetail_Click(object sender, MouseButtonEventArgs e)
    {
        if (string.IsNullOrEmpty(_detailCopyPath)) return;

        try
        {
            Clipboard.SetText(_detailCopyPath);
            HintService.Hint(Lang.Text("Bedrock.Status.PathCopied"), HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 复制安装路径失败");
            HintService.Hint(Lang.Text("Bedrock.Status.PathCopyFailed"), HintType.Error);
        }
    }

    #region 下载路径

    /// <summary>刷新界面上的基岩版下载路径。</summary>
    private void UpdateBedrockPathDisplay()
    {
        LabBedrockPath.Text = ModBedrockInstance.DataRoot;
        LabBedrockPath.ToolTip = BedrockVersionsDir;
        BtnBedrockPathReset.Visibility = string.IsNullOrWhiteSpace(Config.Launch.BedrockFolder)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ChangeBedrockPath_Click(object sender, MouseButtonEventArgs e)
    {
        if (HasActiveBedrockTask())
        {
            HintService.Hint(Lang.Text("Bedrock.Folder.ChangePathBusy"), HintType.Error);
            return;
        }

        var folder = SystemDialogs.SelectFolder(Lang.Text("Bedrock.Folder.ChangePathTitle"), ModBedrockInstance.DataRoot);
        if (string.IsNullOrWhiteSpace(folder)) return;

        ApplyBedrockPath(folder);
    }

    private void ResetBedrockPath_Click(object sender, EventArgs e)
    {
        if (HasActiveBedrockTask())
        {
            HintService.Hint(Lang.Text("Bedrock.Folder.ChangePathBusy"), HintType.Error);
            return;
        }

        ApplyBedrockPath("");
    }

    private bool HasActiveBedrockTask() => _downloadingVersions.Count > 0 || _installingVersions.Count > 0;

    /// <summary>保存新的下载路径；folder 为空表示恢复默认的启动器目录。</summary>
    private void ApplyBedrockPath(string folder)
    {
        try
        {
            var target = Path.TrimEndingDirectorySeparator(folder.Trim());
            // 选中的就是默认目录时按“未自定义”处理，避免多出一个无意义的记录
            var defaultRoot = Path.TrimEndingDirectorySeparator(
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".minecraft", "bedrock"));
            if (string.Equals(target, defaultRoot, StringComparison.OrdinalIgnoreCase))
                target = "";

            if (string.IsNullOrEmpty(target))
            {
                Config.Launch.BedrockFolder = "";
            }
            else
            {
                // 提前创建，路径不可写时立刻提示，避免下载开始后才失败
                Directory.CreateDirectory(target);
                Config.Launch.BedrockFolder = target;
            }

            UpdateBedrockPathDisplay();
            DetectBedrockInstallation();
            HintService.Hint(
                string.IsNullOrEmpty(Config.Launch.BedrockFolder)
                    ? Lang.Text("Bedrock.Folder.PathReset")
                    : Lang.Text("Bedrock.Folder.PathChanged", ModBedrockInstance.DataRoot),
                HintType.Success);
            ModBase.Log($"[Bedrock] 基岩版下载路径已切换到 {ModBedrockInstance.DataRoot}", ModBase.LogLevel.Normal);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[Bedrock] 更改基岩版下载路径失败（{folder}）", ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Bedrock.Folder.PathChangeFailed", ex.Message));
        }
    }

    #endregion

    private void PageBedrockRight_Loaded(object sender, RoutedEventArgs e)
    {
        if (isLoad) return;
        isLoad = true;

        // 上次启动器退出时若隔离未还原，%APPDATA% 下会残留目录联接，启动时先恢复共享数据目录
        _ = Task.Run(() =>
        {
            if (!ModBedrockIsolation.IsAnyGameRunning())
                ModBedrockIsolation.Restore();
        });

        CheckIsolation.Checked = Config.Launch.BedrockVersionIsolation;
        RefreshLaunchLogVisibility();
        UpdateBedrockPathDisplay();
        DetectBedrockInstallation();
        RefreshLocalVersions();
        LoadVersionList();
    }

    #region 启动检测

    public void RefreshPage()
    {
        RefreshLaunchLogVisibility();
        UpdateBedrockPathDisplay();
        DetectBedrockInstallation();
        RefreshLocalVersions();
        LoadVersionList();
        RefreshCurrentInstanceCard();
    }

    /// <summary>刷新右侧「当前实例」卡片，切换实例后立刻能看到变化。</summary>
    private void RefreshCurrentInstanceCard()
    {
        try
        {
            var versions = ModBedrockInstance.GetLocalVersions();
            var versionId = Config.Launch.BedrockSelectedVersion;
            if (string.IsNullOrWhiteSpace(versionId) || !versions.Contains(versionId))
                versionId = versions.Count > 0 ? versions[0] : "";
            if (string.IsNullOrWhiteSpace(versionId))
            {
                LabCurrentInstance.Text = Lang.Text("Bedrock.Right.Current.None");
                LabCurrentVersion.Text = "";
                LabCurrentLoader.Text = "";
                LabCurrentPath.Text = ModBedrockInstance.VersionsDirectory;
                return;
            }

            LabCurrentInstance.Text =
                ModBedrockInstance.GetDisplayName(ModBedrockInstance.VersionsDirectory, versionId);
            LabCurrentVersion.Text = Lang.Text("Bedrock.Status.Version", versionId) + " · " + ChannelLabel(versionId);
            LabCurrentLoader.Text = Lang.Text("Bedrock.Right.Current.Loader", ModBedrockLoader.GetLoader(versionId));
            LabCurrentPath.Text =
                ModBedrockInstance.GetInstanceFolder(ModBedrockInstance.VersionsDirectory, versionId);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 刷新当前实例卡片失败", ModBase.LogLevel.Debug);
        }
    }

    /// <summary>只刷新「当前实例」卡片，供实例选择浮层实时联动，不做检测与联网。</summary>
    public void RefreshInstanceCard() => RefreshCurrentInstanceCard();

    private static string ChannelLabel(string versionId) => ModBedrockInstance.GetChannel(versionId) switch
    {
        "preview" => Lang.Text("Download.Bedrock.Channel.Preview"),
        "beta" => Lang.Text("Download.Bedrock.Channel.Beta"),
        _ => Lang.Text("Download.Bedrock.Channel.Release")
    };

    private string? _lastLaunchLogLine;
    private bool _logStarted;

    /// <summary>「启动日志」卡片是否显示，跟随设置里的启动日志开关（调试模式强制显示）。</summary>
    public void RefreshLaunchLogVisibility()
    {
        if (CardLaunchLog is null) return;
        CardLaunchLog.Visibility = States.UI.ShowLaunchLog || ModBase.modeDebug
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>把启动过程的每一步写进右侧「启动日志」卡片。</summary>
    private void AppendLaunchLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (string.Equals(line, _lastLaunchLogLine, StringComparison.Ordinal)) return;
        _lastLaunchLogLine = line;

        void Apply()
        {
            if (LabLaunchLog is null) return;
            var builder = new System.Text.StringBuilder();
            if (_logStarted && !string.IsNullOrWhiteSpace(LabLaunchLog.Text))
                builder.Append(LabLaunchLog.Text.TrimEnd('\n')).Append('\n');
            builder.Append(DateTime.Now.ToString("HH:mm:ss")).Append("  ").Append(line);
            _logStarted = true;
            var all = builder.ToString().Split('\n');
            if (all.Length > 200) all = all[(all.Length - 200)..];
            LabLaunchLog.Text = string.Join('\n', all);
        }

        if (Dispatcher.CheckAccess()) Apply();
        else ModBase.RunInUi(Apply);
    }

    public bool IsBedrockInstalled { get; private set; }
    public string? BedrockVersion { get; private set; }
    public string? BedrockInstallPath { get; private set; }

    private bool _detecting;
    private bool _isStorePackage;
    // GDK 便携版：解包后直接运行 Minecraft.Windows.exe，不注册系统包
    private bool _isGdkPortable;

    private int _detectionGeneration;
    private bool _rescanQueued;

    private void QueueRegistrationScan()
    {
        if (_rescanQueued) return;
        _rescanQueued = true;
        _ = ResumeScanAsync();

        async Task ResumeScanAsync()
        {
            var ready = await BedrockAppxDeployment.WaitForIdleAsync().ConfigureAwait(false);
            ModBase.RunInUi(() =>
            {
                _rescanQueued = false;
                if (ready) DetectBedrockInstallation();
            });
        }
    }

    private void ShowDelayedDeployment(bool dependency)
    {
        ModBase.RunInUi(() =>
        {
            if (!dependency)
            {
                InvalidateRegistration();
                QueueRegistrationScan();
            }
            LabStatus.Text = Lang.Text("Bedrock.Install.DeploymentPending");
            LabDetail.Text = Lang.Text("Bedrock.Install.DeploymentWaiting");
            ModBase.Log("[Bedrock] " + LabDetail.Text, ModBase.LogLevel.Hint, userSummary: LabDetail.Text);
        });
    }

    private void InvalidateRegistration()
    {
        // 超时后部署可能才完成，不能让超时前启动的检测把旧目录重新写回来。
        _detectionGeneration++;
        _detecting = false;
        _registeredVersionId = null;
        if (!_isGdkPortable) ApplyInstallationState(null, null, null);
    }

    public void DetectBedrockInstallation()
    {
        if (_detecting) return;
        if (_launching || _switchingVersion || _installingVersions.Count != 0 ||
            !BedrockAppxDeployment.TrySnapshot(out var deploymentGeneration))
        {
            QueueRegistrationScan();
            return;
        }
        _detecting = true;
        var generation = _detectionGeneration;

        // 检测需要调用 PowerShell 并遍历目录，放到后台线程执行，避免界面卡住导致按钮看起来点不动
        _ = Task.Run(() =>
        {
            // 已注册的 UWP 包优先；没有注册包时回退到启动器解包的 GDK 便携版
            var portable = FindPortableGdkInstallation();
            var bedrockPath = FindBedrockInstallation() ?? portable?.Path;
            var (bedrockVersion, signatureKind) = GetBedrockPackageInfo();
            if (portable is not null && string.Equals(bedrockPath, portable.Value.Path, StringComparison.OrdinalIgnoreCase))
                bedrockVersion = portable.Value.Version;
            Dispatcher.Invoke(() =>
            {
                if (generation != _detectionGeneration) return;
                _detecting = false;
                if (_launching || _switchingVersion || _installingVersions.Count != 0 ||
                    !BedrockAppxDeployment.IsCurrent(deploymentGeneration))
                {
                    QueueRegistrationScan();
                    return;
                }
                ApplyInstallationState(bedrockPath, bedrockVersion, signatureKind);
            });
        });
    }

    // 等待提示不拥有按钮状态，完成或失败时都以仍在执行的任务为准。
    private void RefreshLaunchAvailability()
    {
        BtnLaunch.IsEnabled = _installingVersions.Count == 0 && !_switchingVersion && !_launching;
    }

    private void ApplyInstallationState(string? bedrockPath, string? bedrockVersion, string? signatureKind)
    {
        IsBedrockInstalled = !string.IsNullOrEmpty(bedrockPath);
        BedrockVersion = bedrockVersion;
        BedrockInstallPath = bedrockPath;
        _isStorePackage = string.Equals(signatureKind, "Store", StringComparison.OrdinalIgnoreCase);
        _isGdkPortable = !string.IsNullOrEmpty(bedrockPath) && IsPortableGdkPath(bedrockPath);
        if (!string.IsNullOrEmpty(bedrockPath))
        {
            ShapeStatusDot.Fill = (Brush)FindResource("ColorBrush3");
            LabStatus.Text = Lang.Text("Bedrock.Status.Detected");
            LabDetail.Text = Lang.Text("Bedrock.Status.CopyPathHint");
            LabVersion.Text = string.IsNullOrEmpty(bedrockVersion)
                ? "Minecraft Bedrock Edition"
                : Lang.Text("Bedrock.Status.Version", bedrockVersion);
            BtnLaunch.Text = Lang.Text("Bedrock.Action.Launch");
        }
        else
        {
            ShapeStatusDot.Fill = (Brush)FindResource("ColorBrushGray4");
            LabStatus.Text = Lang.Text("Bedrock.Status.NotFound");
            LabDetail.Text = Lang.Text("Bedrock.Status.DownloadOrImportHint");
            LabVersion.Text = Lang.Text("Bedrock.Status.NotInstalled");
            BtnLaunch.Text = Lang.Text("Bedrock.Action.Download");
        }

        RefreshLaunchAvailability();
        // 检测结果会影响「已安装」标记，重新渲染本地版本行
        RefreshLocalVersions();
        RefreshUpdateHint();
        // 同步刷新左侧页面的状态，否则左侧会一直停留在检测前的“未检测到”
        ModMain.frmBedrockLeft?.RefreshStatus();
    }

    /// <summary>
    ///     版本隔离开关：GDK 便携版可以在启动前把共享数据目录指向版本自己的目录。
    /// </summary>
    private void CheckIsolation_OnChange(object sender, bool user)
    {
        // 仅处理用户操作，代码里设置 Checked 时不做任何事
        if (!user || sender is not MyCheckBox checkBox) return;

        if (checkBox.Checked != true)
        {
            if (ModBedrockIsolation.IsAnyGameRunning())
            {
                checkBox.SetChecked(true, false);
                ModBase.Log("[Bedrock] 基岩版正在运行，无法关闭版本隔离", ModBase.LogLevel.Hint,
                    userSummary: Lang.Text("Bedrock.Isolation.RunningHint"));
                return;
            }

            ModBedrockIsolation.Restore();
            Config.Launch.BedrockVersionIsolation = false;
            ModBase.Log("[Bedrock] 已关闭基岩版版本隔离", ModBase.LogLevel.Normal);
            return;
        }

        if (!_isGdkPortable || string.IsNullOrEmpty(BedrockInstallPath))
        {
            checkBox.SetChecked(false, false);
            ModBase.Log("[Bedrock] 版本隔离仅支持 GDK 便携版", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Bedrock.Isolation.GdkOnly"));
            return;
        }

        if (ModBedrockIsolation.IsAnyGameRunning())
        {
            checkBox.SetChecked(false, false);
            ModBase.Log("[Bedrock] 请先关闭正在运行的基岩版", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Bedrock.Isolation.RunningHint"));
            return;
        }

        try
        {
            ModBedrockIsolation.Apply(BedrockInstallPath, BedrockVersion ?? Path.GetFileName(BedrockInstallPath));
            Config.Launch.BedrockVersionIsolation = true;
            ModBase.Log("[Bedrock] 已启用基岩版版本隔离", ModBase.LogLevel.Normal);
        }
        catch (Exception ex)
        {
            checkBox.SetChecked(false, false);
            ModBase.Log(ex, "启用基岩版版本隔离失败", ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Bedrock.Isolation.Failed", ex.Message));
        }
    }

    /// <summary>
    ///     版本列表加载完成（或重新检测）后，比较已安装包版本与最新正式版。
    ///     商店版包由 Microsoft Store 负责更新，商店安装的包无法由启动器侧载升级。
    /// </summary>
    private void RefreshUpdateHint()
    {
        if (BtnUpdate is null) return;

        if (!IsBedrockInstalled || !_isStorePackage || _isGdkPortable || _versionCache is null)
        {
            BtnUpdate.Visibility = Visibility.Collapsed;
            return;
        }

        JsonObject? latest = null;
        foreach (var node in _versionCache)
        {
            if (node is JsonObject version && version["packageVersion"] is not null)
            {
                latest = version;
                break;
            }
        }

        var latestPackageVersion = latest is null ? "" : (string)latest["packageVersion"] ?? "";
        if (string.IsNullOrEmpty(latestPackageVersion) ||
            string.IsNullOrEmpty(BedrockVersion) ||
            !Version.TryParse(latestPackageVersion, out var latestVer) ||
            !Version.TryParse(BedrockVersion, out var currentVer) ||
            currentVer >= latestVer)
        {
            BtnUpdate.Visibility = Visibility.Collapsed;
            return;
        }

        var latestGameVersion = (string)latest["id"] ?? latestPackageVersion;
        BtnUpdate.Text = Lang.Text("Bedrock.Action.UpdateToVersion", latestGameVersion);
        BtnUpdate.Visibility = Visibility.Visible;
        LabVersion.Text = Lang.Text("Bedrock.Status.VersionWithLatest", BedrockVersion, latestGameVersion);
    }

    private void BtnUpdate_Click(object sender, MouseButtonEventArgs e)
    {
        try
        {
            // 商店版基岩版由 Microsoft Store 分发，只能通过商店更新
            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-windows-store://downloadsandupdates",
                UseShellExecute = true
            });
            LabDetail.Text = Lang.Text("Bedrock.Store.Opened");
            ModBase.Log("[Bedrock] 正在打开 Microsoft Store 更新页面");
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "打开 Microsoft Store 失败", ModBase.LogLevel.Hint,
                Lang.Text("Bedrock.Store.CannotOpen"));
        }
    }

    private static (string? Version, string? SignatureKind) GetBedrockPackageInfo()
    {
        try
        {
            var output = ModBase.ShellAndGetOutput("powershell.exe",
                "-NoProfile -Command \"$p = Get-AppxPackage -Name 'Microsoft.Minecraft*' | Select-Object -First 1; if ($p) { $p.Version.ToString() + '|' + $p.SignatureKind }\"",
                timeout: 10000);
            if (!string.IsNullOrEmpty(output) && !output.Contains("Exception"))
            {
                var trimmed = output.Trim();
                if (trimmed.Length == 0) return (null, null);

                var parts = trimmed.Split('|');
                var version = parts[0].Trim();
                var signatureKind = parts.Length > 1 ? parts[1].Trim() : "";
                return (version.Length == 0 ? null : version,
                    signatureKind.Length == 0 ? null : signatureKind);
            }
        }
        catch { }
        return (null, null);
    }

    private static string? FindBedrockInstallation()
    {
        try
        {
            var output = ModBase.ShellAndGetOutput("powershell.exe",
                "-NoProfile -Command \"Get-AppxPackage -Name Microsoft.Minecraft* | Select-Object -ExpandProperty InstallLocation\"",
                timeout: 10000);
            if (!string.IsNullOrEmpty(output) && !output.Contains("Exception"))
            {
                // UWP 版与 GDK 版同时安装时会返回多行，整段 Trim 后不是一个有效路径，
                // 会被误判成「未安装」，所以逐行取第一个真实存在的目录
                foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim();
                    if (Directory.Exists(trimmed))
                        return trimmed;
                }
            }
        }
        catch { }

        try
        {
            // 新版为 Minecraft.Windows.exe，1.16 及更早的旧版为 Minecraft.Win10.DX11.exe
            foreach (var exeName in new[] { "Minecraft.Windows.exe", "Minecraft.Win10.DX11.exe" })
            {
                var path = SearchForFile(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), exeName);
                if (!string.IsNullOrEmpty(path)) return path;

                path = SearchForFile(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), exeName);
                if (!string.IsNullOrEmpty(path)) return path;
            }
        }
        catch { }

        try
        {
            var path = SearchForDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "com.mojang");
            if (!string.IsNullOrEmpty(path)) return path;
        }
        catch { }

        return null;
    }

    private static string? SearchForFile(string rootDir, string fileName)
    {
        try
        {
            foreach (var file in Directory.GetFiles(rootDir, fileName, SearchOption.AllDirectories))
                return file;
        }
        catch { }
        return null;
    }

    private static string? SearchForDirectory(string rootDir, string dirName)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(rootDir, dirName, SearchOption.AllDirectories))
                return dir;
        }
        catch { }
        return null;
    }

    /// <summary>
    ///     该版本是否为 GDK 版（版本目录内保存的是 .msixvc 而不是 .appx）。
    /// </summary>
    private static bool IsGdkVersion(string versionId)
    {
        var dir = ModBedrockUwp.GetVersionDirectory(BedrockVersionsDir, versionId);
        return GetPackageFiles(dir).Any(ModBedrockGdk.IsGdkPackage);
    }

    /// <summary>
    ///     路径是否为可直接运行的 GDK 便携版目录：extracted\&lt;版本号&gt; 或版本目录本身。
    /// </summary>
    private static bool IsPortableGdkPath(string path)
    {
        try
        {
            var root = Path.GetFullPath(BedrockVersionsDir).TrimEnd(Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            var segments = full[(root.Length + 1)..].Split(Path.DirectorySeparatorChar);
            var versionIndex = segments[0].Equals("extracted", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            if (segments.Length <= versionIndex || string.IsNullOrEmpty(segments[versionIndex])) return false;

            // UWP 版虽然也有 Minecraft.Windows.exe，但必须注册成系统包才能启动，不能当便携版直接跑
            return ModBedrockGdk.IsGdkBuild(full);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     查找某个版本可直接运行的 GDK 目录：优先 extracted\&lt;版本号&gt;，其次是版本目录本身。
    ///     不是 GDK 构建或还没解包时返回 null，由调用方继续走 UWP 的包注册流程。
    /// </summary>
    private static string? FindPortableGdkDirectory(string versionId)
    {
        foreach (var root in new[] { Path.Combine(BedrockVersionsDir, "extracted"), BedrockVersionsDir })
        {
            var directory = ModBedrockUwp.GetVersionDirectory(root, versionId);
            if (ModBedrockGdk.IsGdkBuild(directory)) return directory;
        }

        return null;
    }

    /// <summary>
    ///     在已解包目录中寻找可用的 GDK 便携版，取版本号最高的一个。
    /// </summary>
    private static (string Path, string Version)? FindPortableGdkInstallation()
    {
        try
        {
            (string Path, string Version)? best = null;
            foreach (var root in new[] { Path.Combine(BedrockVersionsDir, "extracted"), BedrockVersionsDir })
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.GetDirectories(root))
                {
                    var versionId = Path.GetFileName(dir);
                    if (versionId.Equals("extracted", StringComparison.OrdinalIgnoreCase) ||
                        versionId.Equals("cache", StringComparison.OrdinalIgnoreCase) ||
                        versionId.StartsWith('.')) continue;
                    if (!ModBedrockGdk.IsGdkBuild(dir)) continue;
                    if (best is null || ModDownload.CompareBedrockVersions(versionId, best.Value.Version) > 0)
                        best = (dir, versionId);
                }
            }

            return best;
        }
        catch
        {
            return null;
        }
    }

    public void BtnLaunch_Click(object sender, MouseButtonEventArgs e)
    {
        ModBase.Log(
            $"[Bedrock] 启动请求：选中={Config.Launch.BedrockSelectedVersion}，已安装={IsBedrockInstalled}，本地版本={(string.Join(",", ModBedrockInstance.GetLocalVersions()))}",
            ModBase.LogLevel.Debug);
        // 实例选择页选中的实例优先：数据目录里存在就直接启动，
        // 不依赖系统里是否注册过基岩版（便携版/自己解包的版本本来就不在系统注册表里）
        var selectedInstance = Config.Launch.BedrockSelectedVersion;
        if (!string.IsNullOrEmpty(selectedInstance) &&
            ModBedrockInstance.GetLocalVersions().Contains(selectedInstance))
        {
            LaunchLocalVersion(selectedInstance);
            return;
        }

        if (!IsBedrockInstalled)
        {
            // 尚未检测到安装（或检测仍在后台进行），刷新一次检测并引导到下载列表
            DetectBedrockInstallation();
            PanVersionList.BringIntoView();
            return;
        }

        // 记住的选中版本优先：当前注册的不是它时，先切换到该版本
        var selected = Config.Launch.BedrockSelectedVersion;
        if (!string.IsNullOrEmpty(selected) && _localVersionIds.Contains(selected) &&
            !string.Equals(selected, _registeredVersionId, StringComparison.OrdinalIgnoreCase))
        {
            LaunchLocalVersion(selected);
            return;
        }

        LaunchBedrock();
    }

    #region 启动进度

    /// <summary>开始显示启动进度条，并禁用启动按钮直到本次启动结束。</summary>
    private void BeginLaunchProgress(string detail)
    {
        _launching = true;
        _launchGeneration++;
        _launchActualProgress = 0.02d;
        BedrockStageBar.Visibility = Visibility.Visible;
        _launchShownProgress = 0d;
        ProgressBedrockFinished.Width = new GridLength(0d, GridUnitType.Star);
        ProgressBedrockUnfinished.Width = new GridLength(1d, GridUnitType.Star);
        PanLaunchProgress.Visibility = Visibility.Visible;
        LoadLaunching.State.LoadingState = MyLoading.MyLoadingState.Run;
        RefreshLaunchAvailability();
        LabStatus.Text = Lang.Text("Bedrock.Status.Launching");
        LabDetail.Text = detail;
        AppendLaunchLog(Lang.Text("Bedrock.Status.Launching") + " " + detail);
        ModMain.frmBedrockLeft?.ShowLaunchOverlay(
            ModBedrockInstance.GetDisplayName(ModBedrockInstance.VersionsDirectory, Config.Launch.BedrockSelectedVersion),
            _isGdkPortable);
        _launchProgressTimer.Start();
    }

    /// <summary>推进到实际阶段进度（只会前进），可在后台线程调用。</summary>
    private void SetLaunchStage(double progress, string? detail = null, bool waitingForWindow = false)
    {
        void Apply()
        {
            if (!_launching) return;
            if (progress > _launchActualProgress) _launchActualProgress = progress;
            // 系统未提供出窗进度，保留加载动画与计时，避免定时器反复刷新相同的百分比。
            BedrockStageBar.Visibility = waitingForWindow ? Visibility.Hidden : Visibility.Visible;
            if (waitingForWindow) _launchProgressTimer.Stop();
            else _launchProgressTimer.Start();
            if (detail is not null)
            {
                LabDetail.Text = detail;
                AppendLaunchLog(detail);
                ModMain.frmBedrockLeft?.SetLaunchOverlayProgress(waitingForWindow ? null : progress, detail);
            }
        }

        if (Dispatcher.CheckAccess()) Apply();
        else ModBase.RunInUi(Apply);
    }

    /// <summary>结束本次启动：成功时先补满进度条再收起，失败时立即收起并显示错误。</summary>
    private void EndLaunchProgress(bool success, string status, string detail)
    {
        void Apply()
        {
            LabStatus.Text = status;
            LabDetail.Text = detail;
            AppendLaunchLog(string.IsNullOrWhiteSpace(detail) ? status : status + "：" + detail);
            ModMain.frmBedrockLeft?.EndLaunchOverlay(success, detail);
            LoadLaunching.State.LoadingState = MyLoading.MyLoadingState.Stop;

            if (!success)
            {
                _launching = false;
                _launchProgressTimer.Stop();
                PanLaunchProgress.Visibility = Visibility.Collapsed;
                RefreshLaunchAvailability();
                return;
            }

            _launchActualProgress = 1d;
            var generation = ++_launchGeneration;
            _ = Task.Run(async () =>
            {
                await Task.Delay(700);
                ModBase.RunInUi(() =>
                {
                    // 期间用户可能已经开始下一次启动，只有仍是本次启动才收起
                    if (generation != _launchGeneration) return;
                    _launching = false;
                    _launchProgressTimer.Stop();
                    PanLaunchProgress.Visibility = Visibility.Collapsed;
                    RefreshLaunchAvailability();
                });
            });
        }

        if (Dispatcher.CheckAccess()) Apply();
        else ModBase.RunInUi(Apply);
    }

    /// <summary>
    ///     把本次启动计入总启动次数：每次启动都计一次，
    ///     在游戏进程 / 包真正拉起后调用，不依赖窗口检测是否成功（与 Java 版一致）。
    /// </summary>
    private static void CountLaunch()
    {
        States.System.LaunchCount += 1;
    }

    /// <summary>
    ///     切换版本时已用 BeginLaunchProgress 占住了启动状态，切换成功后紧接着调用 LaunchBedrock
    ///     会被开头的防重入检查直接挡回去，游戏根本不会启动。这里先解除占用，让启动流程重新走一遍。
    /// </summary>
    private void ReleaseLaunchGate()
    {
        _launching = false;
        RefreshLaunchAvailability();
        _launchProgressTimer.Stop();
        LoadLaunching.State.LoadingState = MyLoading.MyLoadingState.Stop;
    }

    /// <summary>
    ///     启动流程提前退出（找不到安装包等）时收起进度条。
    ///     不收起的话浮层会一直转圈，看起来就像「点了启动没反应」。
    /// </summary>
    private void AbortLaunch(string status, string detail)
    {
        _launching = false;

        void Apply()
        {
            _launchProgressTimer.Stop();
            LoadLaunching.State.LoadingState = MyLoading.MyLoadingState.Stop;
            PanLaunchProgress.Visibility = Visibility.Collapsed;
            RefreshLaunchAvailability();
            LabStatus.Text = status;
            LabDetail.Text = detail;
            ModMain.frmBedrockLeft?.EndLaunchOverlay(false, detail);
        }

        if (Dispatcher.CheckAccess()) Apply();
        else ModBase.RunInUi(Apply);
    }

    private void LaunchProgressTimer_Tick(object? sender, EventArgs e)
    {
        if (!_launching) return;
        // 向实际进度靠一点，避免进度条看起来一直在跳
        if (_launchActualProgress >= _launchShownProgress)
            _launchShownProgress += (_launchActualProgress - _launchShownProgress) * 0.2d + 0.005d;
        if (_launchActualProgress <= _launchShownProgress)
            _launchShownProgress = _launchActualProgress;
        if (_launchShownProgress > 1d) _launchShownProgress = 1d;

        // 每次 Tick 用同名动画覆盖上一帧，让两列宽度平滑跟随
        ModAnimation.AniStart(new[]
        {
            ModAnimation.AaGridLengthWidth(ProgressBedrockFinished,
                _launchShownProgress - ProgressBedrockFinished.Width.Value, 260,
                ease: new ModAnimation.AniEaseOutFluent()),
            ModAnimation.AaGridLengthWidth(ProgressBedrockUnfinished,
                1d - _launchShownProgress - ProgressBedrockUnfinished.Width.Value, 260,
                ease: new ModAnimation.AniEaseOutFluent())
        }, "Bedrock Launch Progress");
    }

    private void ReportWindowWait(int seconds) => ModBase.RunInUi(() =>
    {
        if (!_launching || BedrockStageBar.Visibility != Visibility.Hidden) return;
        var detail = Lang.Text("Bedrock.Launch.Stage.WaitingElapsed", seconds);
        LabDetail.Text = detail;
        ModMain.frmBedrockLeft?.SetLaunchOverlayProgress(null, detail);
    });

    #endregion

    public async void LaunchBedrock()
    {
        if (_launching) return;
        if (!BedrockAppxDeployment.TrySnapshot(out var launchGeneration))
        {
            var message = BedrockAppxDeployment.BusyMessage;
            ModBase.Log("[Bedrock] " + message, ModBase.LogLevel.Hint, userSummary: message);
            return;
        }
        if (string.IsNullOrEmpty(BedrockInstallPath))
        {
            DetectBedrockInstallation();
            return;
        }

        var instancePath = BedrockInstallPath;
        using var reservation = BedrockWindowMonitor.TryReserve(instancePath);
        if (reservation is null) return;
        var version = BedrockVersion;

        // 启动方式由实际目录决定：GDK 目录直接跑主程序，UWP 目录必须走包注册。
        // 只用缓存标记的话，切换版本后可能沿用上一个版本的启动方式（例如把 UWP 版当便携版裸跑）
        var portable = _isGdkPortable = IsPortableGdkPath(instancePath);

        BeginLaunchProgress(Lang.Text("Bedrock.Status.CallingSystem"));

        // 启动同样需要调用 PowerShell 与注册包，放到后台线程执行
        await Task.Run(async () =>
        {
            Process? process = null;
            BedrockIsolationSession? isolationSession = null;
            var waitingForActivation = false;
            var watchingExit = false;
            IDisposable? deployment = null;
            try
            {
                deployment = BedrockAppxDeployment.Reserve(ShowDelayedDeployment, launchGeneration);
                // GDK 便携版不经过系统包注册，直接运行解包目录里的主程序，可与其他版本同时运行
                if (portable)
                {
                    var installPath = instancePath;

                    // 版本隔离：启动前把共享数据目录指向该版本自己的目录，游戏退出后还原
                    if (Config.Launch.BedrockVersionIsolation)
                    {
                        SetLaunchStage(0.08, Lang.Text("Bedrock.Launch.Stage.Isolation"));
                        try
                        {
                            // 使用带启动租约的会话：游戏尚未出现时不会被其他还原逻辑误删隔离目录
                            isolationSession = ModBedrockIsolation.BeginSession(installPath,
                                version ?? Path.GetFileName(installPath));
                        }
                        catch (Exception ex)
                        {
                            // 共享根可能仍指向其他实例，隔离失败时继续启动会写入错误的存档目录。
                            var message = Lang.Text("Bedrock.Isolation.Failed", ex.Message);
                            ModBase.Log(ex, "启用基岩版版本隔离失败，已阻止启动", ModBase.LogLevel.Hint,
                                userSummary: message);
                            EndLaunchProgress(false, Lang.Text("Bedrock.Status.LaunchFailed"), message);
                            return;
                        }
                    }

                    SetLaunchStage(0.25, Lang.Text("Bedrock.Launch.Stage.Starting"));

                    // 原版加载器优先尝试注册式启动：注册后的包具备包身份与完整授权，
                    // 不会像裸跑那样被当作试用版而要求「解锁完整游戏」；
                    // LeviLamina / BLoader 需要注入 DLL，只能直接运行解包目录里的主程序。
                    // preload 目录内有 DLL 时同样必须裸跑，注册式启动由 explorer 拉起进程，无法注入。
                    var loader = ModBedrockLoader.GetLoader(version);

                    // 启动前按「已选中的基岩版账号」准备会话。内存里的会话只在本次运行有效，
                    // 重启启动器后会为空，必须用保存的 refresh_token 续期；
                    // 否则注入链路不会启用，游戏会退回系统登录的 Xbox 账号。
                    SetLaunchStage(0.14, Lang.Text("Bedrock.Account.Preparing"));
                    BLoaderXUserBridge.Session? xuserSession;
                    try
                    {
                        xuserSession = ModBedrockAccounts.EnsureActiveSessionAsync().GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        // 明确失败，而不是悄然用系统账号启动——那正是「进游戏还是本机账号」的原因
                        ModBase.Log(ex, "准备基岩版账号会话失败", ModBase.LogLevel.Hint,
                            userSummary: Lang.Text("Bedrock.Account.SessionExpired"));
                        EndLaunchProgress(false, Lang.Text("Bedrock.Status.LaunchFailed"),
                            Lang.Text("Bedrock.Account.SessionExpired"));
                        return;
                    }

                    var useBLoader = loader == ModBedrockLoader.BLoader || xuserSession is not null;

                    // LeviLamina 需要按游戏版本通过 lip 安装（会给 Minecraft.Windows.exe 打补丁）
                    if (loader == ModBedrockLoader.LeviLamina)
                    {
                        SetLaunchStage(0.12, Lang.Text("Bedrock.Loader.LeviLamina.Preparing"));
                        try
                        {
                            ModBedrockLeviLamina.EnsureInstalled(installPath, version ?? "");
                        }
                        catch (Exception ex)
                        {
                            ModBase.Log(ex, "LeviLamina 安装失败，本次按原版启动",
                                ModBase.LogLevel.Hint,
                                userSummary: Lang.Text("Bedrock.Loader.LeviLamina.Failed", ex.Message));
                        }
                    }

                    // BLoader 按需释放并校验 DLL；登录会话存在时即使用户选的是原版加载器也必须启用。
                    if (useBLoader)
                    {
                        SetLaunchStage(0.18, Lang.Text("Bedrock.Loader.BLoader.Preparing"));
                        try
                        {
                            ModBedrockBLoader.EnsureInstalled();
                        }
                        catch (Exception ex)
                        {
                            ModBase.Log(ex, "BLoader 准备失败，本次按原版启动",
                                ModBase.LogLevel.Hint,
                                userSummary: Lang.Text("Bedrock.Loader.BLoader.Failed", ex.Message));
                        }
                    }

                    var cancelLaunch = false;
                    var hasPreload = ModBedrockMods.GetPreloadFiles(installPath).Length > 0;
                    var register = BedrockGdkLaunchPolicy.CanActivateRegisteredPackage(
                        hasXboxSession: xuserSession is not null, hasPreload: hasPreload,
                        loaderSupportsActivation: loader == ModBedrockLoader.Vanilla);
                    string? registeredAppId = null;
                    var beforeRegistration = register ? BedrockWindowMonitor.CaptureGameProcesses() : null;
                    var registeredProcess = register
                        ? TryLaunchGdkRegistered(installPath, version, out cancelLaunch, out registeredAppId)
                        : null;
                    if (registeredProcess is not null)
                    {
                        var registeredMods = ModBedrockGdk.GetMods(installPath, version, xuserSession: null);
                        if (registeredMods.Count > 0)
                            registeredProcess = ModBedrockMods.AttachToExistingProcess(
                                registeredProcess, registeredMods);

                        SetLaunchStage(0.6, Lang.Text("Bedrock.Launch.Stage.WaitingWindow"), waitingForWindow: true);
                    }
                    else if (cancelLaunch)
                    {
                        AbortLaunch(Lang.Text("Minecraft.Launch.Cancelled"), "");
                        return;
                    }
                    else
                    {
                        process = ModBedrockGdk.Launch(installPath, null, version, xuserSession)
                                  ?? throw new FileNotFoundException(Lang.Text("Bedrock.Gdk.ExecutableMissing"));
                        SetLaunchStage(0.55, Lang.Text("Bedrock.Launch.Stage.WaitingWindow"), waitingForWindow: true);
                    }

                    CountLaunch();

                    // 无句柄时先等激活判定，再交给隔离后端；避免旧退出监视器在失败后继续占用租约。
                    waitingForActivation = process is null;
                    if (isolationSession is not null && process is not null)
                    {
                        ModBedrockIsolation.RestoreAfterGameExit(isolationSession, process);
                        watchingExit = true;
                    }

                    if (!await BedrockWindowMonitor.WaitAsync(process, ReportWindowWait, EndLaunchProgress,
                            installPath, beforeRegistration, registeredAppId, installPath)) return;

                    // 进程句柄统一在 finally 中回收，隔离还原由后端负责

                    ModBase.Log($"[Bedrock] 正在启动 GDK 版本: {installPath}", ModBase.LogLevel.Normal);
                    SetLaunchStage(0.9);
                    EndLaunchProgress(true, Lang.Text("Bedrock.Status.Launched"), installPath);
                    return;
                }

                // 优先按当前实例的包启动：旧版 Manifest 被设为 AppListEntry=none，
                // minecraft:// 协议可能被商店版或其他版本抢占；直接启动“第一个已安装的基岩版包”
                // 也会在同一台机器注册过多个通道时启动成旧版本
                SetLaunchStage(0.4, Lang.Text("Bedrock.Launch.Stage.Starting"));
                var beforeActivation = BedrockWindowMonitor.CaptureGameProcesses();
                string? targetDirectory = instancePath;
                if (!TryLaunchCurrentPackage(instancePath, out var activatedAppId))
                {
                    if (ModBedrockUwp.LaunchPackage(null, out activatedAppId, out targetDirectory))
                    {
                        ModBase.Log("[Bedrock] 正在启动 Minecraft Bedrock Edition...", ModBase.LogLevel.Normal);
                    }
                    else
                    {
                        (activatedAppId, targetDirectory) = BedrockGameWindow.ProtocolTarget(BedrockGameWindow.QueryProtocol);
                        using var activation = Process.Start(new ProcessStartInfo
                        {
                            FileName = "minecraft://",
                            UseShellExecute = true
                        });
                        ModBase.Log("[Bedrock] 正在通过 minecraft:// 启动 Minecraft Bedrock Edition...");
                    }
                }

                CountLaunch();

                SetLaunchStage(0.6, Lang.Text("Bedrock.Launch.Stage.WaitingWindow"), waitingForWindow: true);
                if (!await BedrockWindowMonitor.WaitAsync(null, ReportWindowWait, EndLaunchProgress,
                        instancePath, beforeActivation, activatedAppId, targetDirectory)) return;

                SetLaunchStage(0.9);
                EndLaunchProgress(true, Lang.Text("Bedrock.Status.Launched"),
                    instancePath);
            }
            catch (Exception ex)
            {
                if (ex is BedrockAppxDeployment.DeploymentTimeoutException timeout)
                {
                    if (!timeout.IsDependency) ModBase.RunInUi(InvalidateRegistration);
                    deployment?.Dispose();
                    EndLaunchProgress(false, Lang.Text("Bedrock.Status.LaunchFailed"), ex.Message);
                    ModBase.RunInUi(DetectBedrockInstallation);
                    return;
                }
                ModBase.Log($"[Bedrock] 启动失败: {ex.Message}", ModBase.LogLevel.Hint,
                    Lang.Text("Bedrock.Launch.Error"));
                EndLaunchProgress(false, Lang.Text("Bedrock.Status.LaunchFailed"), ex.Message);
            }
            finally
            {
                deployment?.Dispose();
                process?.Dispose();
                if (isolationSession is not null && !watchingExit)
                    await ModBedrockIsolation.FinishLaunchAsync(isolationSession, waitingForActivation);
            }
        });
    }

    /// <summary>
    ///     按当前实例目录精确启动其对应的已注册包。
    ///     只有确认系统里注册的包指向这个目录才会启动，避免切到新版本后启动的仍是旧版本。
    /// </summary>
    private static bool TryLaunchCurrentPackage(string instancePath, out string? appId)
    {
        appId = null;
        if (ModBedrockUwp.LaunchInstalledPackageFromDirectory(instancePath, out var detail))
        {
            appId = detail;
            ModBase.Log($"[Bedrock] 正在启动 Minecraft Bedrock Edition: {detail}", ModBase.LogLevel.Normal);
            return true;
        }

        ModBase.Log($"[Bedrock] 无法按当前实例启动（{detail}），改用系统默认的基岩版包", ModBase.LogLevel.Hint);
        return false;
    }

    #region 注册式启动（GDK）

    /// <summary>
    ///     以注册方式启动 GDK 版本，等价于 BedrockBoot 的 RegisterPackageAsync + 开发部署。
    ///     直接运行 Minecraft.Windows.exe 没有包身份与商店授权，游戏会按试用版处理并要求解锁完整游戏；
    ///     注册后的包以开发部署身份运行，可直接进入完整游戏。无法注册时返回 false，由调用方退回直接启动。
    /// </summary>
    private Process? TryLaunchGdkRegistered(string extractDir, string? versionId, out bool cancelLaunch, out string? registeredAppId)
    {
        registeredAppId = null;
        cancelLaunch = false;
        try
        {
            var manifestPath = Path.Combine(extractDir, "AppxManifest.xml");
            if (!File.Exists(manifestPath))
            {
                ModBase.Log("[Bedrock] 解包目录内没有 AppxManifest.xml，改用直接启动", ModBase.LogLevel.Hint);
                return null;
            }

            var identityName = ReadManifestIdentity(manifestPath);
            if (string.IsNullOrEmpty(identityName))
            {
                ModBase.Log("[Bedrock] 无法从清单读取包名，改用直接启动", ModBase.LogLevel.Hint);
                return null;
            }

            // 已按该目录注册过就直接启动，避免每次启动都跑一次耗时的 PowerShell 注册
            if (!IsRegisteredFromDirectory(identityName, extractDir))
            {
                // 带 desktop6:RegistryWriteVirtualization / FileSystemWriteVirtualization 的 GDK 清单
                // 注册时要求 unvirtualizedResources 受信任功能，而清单里没有声明，注册必然报 0x80080204。
                // 改写清单只会把版本目录弄脏（版本号、AppListEntry 都会被改），所以这类版本直接运行主程序
                if (NeedsUnvirtualizedResources(manifestPath))
                {
                    ModBase.Log("[Bedrock] 该 GDK 清单不支持注册式启动，直接运行主程序", ModBase.LogLevel.Debug);
                    return null;
                }

                if (!BedrockDeveloperModePrompt.CanRegister(out cancelLaunch)) return null;

                SetLaunchStage(0.35, Lang.Text("Bedrock.Launch.Stage.Register"));

                // 改写过的清单与旧签名不匹配，注册前按 BedrockBoot 的方式删除签名文件
                var signaturePath = Path.Combine(extractDir, "AppxSignature.p7x");
                if (File.Exists(signaturePath)) File.Delete(signaturePath);

                if (!IsManifestEdited(manifestPath))
                {
                    ModBedrockUwp.EditManifest(extractDir, $"Minecraft {versionId}");
                    ModBase.Log("[Bedrock] 已改写 GDK 清单以支持注册启动", ModBase.LogLevel.Normal);
                }

                var result = BedrockAppxDeployment.Register(manifestPath);
                // 不仅要命令成功，还要确认注册确实落在当前目录，而不是被商店版或其它目录抢占
                if (!result.Succeeded || !IsRegisteredFromDirectory(identityName, extractDir))
                {
                    ModBase.Log($"[Bedrock] 注册 GDK 版本失败或未能确认注册位置，改用直接启动: {result.Error}",
                        ModBase.LogLevel.Hint, userSummary: Lang.Text("Bedrock.Register.Failed"));
                    return null;
                }

                ModBase.Log($"[Bedrock] 已注册版本 {versionId}，以开发部署身份启动可避免「解锁完整游戏」提示",
                    ModBase.LogLevel.Normal);
            }

            if (!ModBedrockUwp.LaunchPackage(identityName, out registeredAppId, out _))
            {
                ModBase.Log("[Bedrock] 已注册但无法通过 AppsFolder 启动，改用直接启动", ModBase.LogLevel.Hint);
                return null;
            }

            // 包激活由 explorer 拉起进程，没有句柄；按路径轮询找到实际进程后返回，
            // 供调用方对它做延迟附加（登录会话 / DLL 注入）。
            var packageProcess = ModBedrockGdk.FindProcessByPath(extractDir, TimeSpan.FromSeconds(30));
            if (packageProcess is null)
            {
                ModBase.Log("[Bedrock] 包激活后未按路径匹配到进程，继续核对应用标识", ModBase.LogLevel.Hint);
                return null;
            }

            ModBase.Log($"[Bedrock] 正在以注册方式启动 GDK 版本 {versionId}", ModBase.LogLevel.Normal);
            return packageProcess;
        }
        catch (Exception ex) when (ex is not BedrockAppxDeployment.DeploymentTimeoutException)
        {
            ModBase.Log(ex, "以注册方式启动 GDK 版本失败，改用直接启动", ModBase.LogLevel.Hint);
            return null;
        }
    }

    /// <summary>该目录是否正是当前注册的包，是的话无需重复注册。</summary>
    private static bool IsRegisteredFromDirectory(string packageName, string directory)
    {
        try
        {
            // 后端会同时校验包标识与 InstallLocation，避免把商店版或其它目录的注册误判成本版本
            return ModBedrockRegistration.IsRegisteredFromDirectory(packageName, directory);
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadManifestIdentity(string manifestPath)
    {
        try
        {
            var match = Regex.Match(File.ReadAllText(manifestPath),
                "<Identity\\s[^>]*Name=\"([^\"]+)\"", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>清单是否已被改写（改写后 AppListEntry 会被设为 none，版本号也会变化）。</summary>
    private static bool IsManifestEdited(string manifestPath)
    {
        try
        {
            return Regex.IsMatch(File.ReadAllText(manifestPath),
                "AppListEntry\\s*=\\s*\"none\"", RegexOptions.IgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     清单关掉了写虚拟化（RegistryWriteVirtualization / FileSystemWriteVirtualization），
    ///     这类 GDK 清单注册时需要 unvirtualizedResources 受限功能，而 EditManifest 会删掉所有 rescap 能力、
    ///     只补回 runFullTrust，改写后注册必然报 0x80080204。这种版本只能直接运行主程序。
    /// </summary>
    private static bool NeedsUnvirtualizedResources(string manifestPath)
    {
        try
        {
            return Regex.IsMatch(File.ReadAllText(manifestPath),
                "RegistryWriteVirtualization|FileSystemWriteVirtualization", RegexOptions.IgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    #endregion

    #endregion

    #region 本地版本管理

    private void RefreshLocalVersions()
    {
        PanLocalVersions.Children.Clear();
        _localVersionIds.Clear();
        UpdateInstalledVersionId();

        var items = new List<(string Id, string FilePath)>();
        if (Directory.Exists(BedrockVersionsDir))
        {
            foreach (var dir in Directory.GetDirectories(BedrockVersionsDir))
            {
                // 跳过安装时的临时解压目录
                if (Path.GetFileName(dir).Equals("extracted", StringComparison.OrdinalIgnoreCase)) continue;

                var files = GetPackageFiles(dir);
                if (files.Count == 0) continue;

                items.Add((Path.GetFileName(dir), files[0]));
            }
        }

        // 与在线列表保持一致：按版本号降序
        items.Sort((a, b) => ModDownload.CompareBedrockVersions(b.Id, a.Id));

        foreach (var item in items)
        {
            _localVersionIds.Add(item.Id);
            PanLocalVersions.Children.Add(BuildLocalCard(item.Id, item.FilePath));
        }

        if (items.Count == 0)
            PanLocalVersions.Children.Add(CreateHintText(Lang.Text("Bedrock.Local.Empty")));

        RefreshVersionRowStates();
    }

    /// <summary>
    ///     判断当前安装的基岩版是否由启动器从某个本地版本注册而来。
    ///     兼容两种布局：extracted\&lt;版本号&gt;（含包束多出来的 inner）与版本目录本身。
    /// </summary>
    private void UpdateInstalledVersionId()
    {
        _registeredVersionId = null;
        if (string.IsNullOrEmpty(BedrockInstallPath)) return;

        try
        {
            var root = Path.GetFullPath(BedrockVersionsDir).TrimEnd(Path.DirectorySeparatorChar);
            var installPath = Path.GetFullPath(BedrockInstallPath).TrimEnd(Path.DirectorySeparatorChar);
            if (!installPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return;

            var segments = installPath[(root.Length + 1)..].Split(Path.DirectorySeparatorChar);
            var versionIndex = segments[0].Equals("extracted", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            if (segments.Length <= versionIndex) return;

            var segment = segments[versionIndex];
            if (!string.IsNullOrEmpty(segment))
                _registeredVersionId = segment;
        }
        catch
        {
            // 路径异常时忽略，仅影响「已安装」标记
        }
    }

    /// <summary>
    ///     构建一个版本实例卡片：版本号、构建类型、包版本与注册状态，右侧常显启动与操作按钮。
    /// </summary>
    private FrameworkElement BuildLocalCard(string versionId, string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        var fileSize = "";
        try
        {
            fileSize = FormatFileSize(new FileInfo(filePath).Length);
        }
        catch
        {
            // 安装包被占用或已删除时忽略大小
        }

        var isInstalling = _installingVersions.Contains(versionId);
        // GDK 便携版只要解包完成就可以直接运行，不需要注册系统包
        var isGdk = IsGdkVersion(versionId);
        var gdkReady = isGdk && ModBedrockGdk.IsInstalled(
            ModBedrockUwp.GetVersionDirectory(Path.Combine(BedrockVersionsDir, "extracted"), versionId));
        var isRegistered = string.Equals(_registeredVersionId, versionId, StringComparison.OrdinalIgnoreCase);
        var isInstalled = !isInstalling && (gdkReady || isRegistered);
        var isSelected = string.Equals(Config.Launch.BedrockSelectedVersion, versionId, StringComparison.OrdinalIgnoreCase);

        var icon = new SvgIconControl
        {
            Icon = isGdk ? "lucide/gamepad-2" : "lucide/box",
            Width = 17,
            Height = 17,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(SvgIconControl.IconBrushProperty,
            isSelected ? "ColorBrushWhite" : isInstalled ? "ColorBrush3" : "ColorBrushGray2");

        // 圆角图标底：当前选中的版本用实色突出，未解包的版本用灰底弱化
        var iconTile = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon
        };
        iconTile.SetResourceReference(Border.BackgroundProperty,
            isSelected ? "ColorBrush3" : isInstalled ? "ColorBrush6" : "ColorBrushGray7");

        var displayName = ModBedrockInstance.GetDisplayName(BedrockVersionsDir, versionId);
        var title = new TextBlock
        {
            Text = displayName,
            ToolTip = string.Equals(displayName, versionId, StringComparison.Ordinal) ? null : versionId,
            FontSize = 14.5,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "ColorBrush1");

        // 构建类型与安装状态都放在标题行，副标题才能独占整行显示版本信息
        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                title,
                CreateChip(isGdk ? "GDK" : "UWP",
                    isGdk ? "ColorBrush6" : "ColorBrushGray7",
                    isGdk ? "ColorBrush2" : "ColorBrushGray2",
                    new Thickness(8, 0, 0, 0)),
                isInstalling
                    ? CreateChip(Lang.Text("Bedrock.Local.Tag.Installing"), "ColorBrushGray7", "ColorBrushGray2",
                        new Thickness(6, 0, 0, 0))
                    : isInstalled
                        ? CreateChip(Lang.Text("Bedrock.Local.Tag.Installed"), "ColorBrush6", "ColorBrush2",
                            new Thickness(6, 0, 0, 0))
                        : CreateChip(Lang.Text("Bedrock.Local.Tag.Downloaded"), "ColorBrushGray7", "ColorBrushGray2",
                            new Thickness(6, 0, 0, 0))
            }
        };
        // 跟随启动按钮的版本需要明确标出，否则只看图标底色难以分辨
        if (isSelected)
            titleRow.Children.Add(CreateChip(Lang.Text("Bedrock.Local.Tag.Selected"), "ColorBrush3", "ColorBrushWhite",
                new Thickness(6, 0, 0, 0)));

        var detailParts = new List<string>();
        if (isInstalled)
        {
            var packageVersion = TryReadExtractedIdentityVersion(versionId);
            if (!string.IsNullOrEmpty(packageVersion)) detailParts.Add(packageVersion);
        }

        if (!string.IsNullOrEmpty(fileSize)) detailParts.Add(fileSize);
        // 版本信息始终包含安装包文件名，方便与下载的包对照
        detailParts.Add(fileName);
        if (gdkReady)
            detailParts.Add(ModBedrockLoader.GetDisplayName(ModBedrockLoader.GetLoader(versionId)));

        var detailText = string.Join("  ·  ", detailParts);
        var detail = new TextBlock
        {
            Text = detailText,
            ToolTip = string.IsNullOrEmpty(detailText) ? null : detailText,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "ColorBrushGray3");

        var info = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Children = { titleRow, detail }
        };

        // 每个已下载的版本都可以直接启动：未注册的版本会先切换注册再启动
        var launchBtn = new MyButton
        {
            Text = Lang.Text("Bedrock.Local.LaunchButton"),
            ColorType = MyButton.ColorState.Highlight,
            Height = 30,
            MinWidth = 70,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !isInstalling,
            ToolTip = isGdk
                ? Lang.Text("Bedrock.Local.LaunchGdk")
                : isInstalled
                    ? Lang.Text("Bedrock.Local.Launch")
                    : Lang.Text("Bedrock.Local.SwitchLaunch")
        };
        launchBtn.Click += (_, _) => LaunchLocalVersion(versionId);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { launchBtn }
        };

        var openFolderBtn = new MyIconButton
        {
            SvgIcon = "lucide/folder-open",
            Tag = versionId,
            Height = 30,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = Lang.Text("Bedrock.Local.OpenFolder")
        };
        openFolderBtn.Click += LocalOpenFolder_Click;
        buttons.Children.Add(openFolderBtn);

        var renameBtn = new MyIconButton
        {
            SvgIcon = "lucide/pencil",
            Tag = versionId,
            Height = 30,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = Lang.Text("Bedrock.Local.Rename")
        };
        renameBtn.Click += LocalRename_Click;
        buttons.Children.Add(renameBtn);

        // 只有已解包的 GDK 便携版才值得复制：复制安装包对 UWP 没有意义
        if (gdkReady)
        {
            var copyBtn = new MyIconButton
            {
                SvgIcon = "lucide/copy",
                Tag = versionId,
                Height = 30,
                Margin = new Thickness(6, 0, 0, 0),
                IsEnabled = !isInstalling,
                ToolTip = Lang.Text("Bedrock.Local.Copy")
            };
            copyBtn.Click += LocalCopy_Click;
            buttons.Children.Add(copyBtn);
        }

        // GDK 便携版解包完成后可以在版本卡片里选择加载器：原版不注入，LeviLamina 注入 mods 内的 DLL
        if (gdkReady)
        {
            var loader = ModBedrockLoader.GetLoader(versionId);
            var loaderBtn = new MyIconButton
            {
                SvgIcon = "lucide/puzzle",
                Tag = versionId,
                Height = 30,
                Margin = new Thickness(8, 0, 0, 0),
                IsEnabled = !isInstalling,
                ToolTip = Lang.Text("Bedrock.Loader.Tooltip", ModBedrockLoader.GetDisplayName(loader))
            };
            loaderBtn.Click += LocalLoader_Click;
            buttons.Children.Add(loaderBtn);
        }

        var installBtn = new MyIconButton
        {
            SvgIcon = "lucide/package-plus",
            Tag = versionId,
            Height = 30,
            Margin = new Thickness(8, 0, 0, 0),
            IsEnabled = !isInstalling
        };
        installBtn.ToolTip = isInstalling
            ? Lang.Text("Bedrock.Local.Installing")
            : isInstalled
                ? Lang.Text("Bedrock.Local.Reinstall")
                : Lang.Text("Bedrock.Local.Install");
        installBtn.Click += LocalInstall_Click;
        buttons.Children.Add(installBtn);

        var deleteBtn = new MyIconButton
        {
            SvgIcon = "lucide/trash-2",
            Theme = MyIconButton.Themes.Red,
            Tag = versionId,
            Height = 30,
            Margin = new Thickness(8, 0, 0, 0),
            IsEnabled = !isInstalling
        };
        deleteBtn.ToolTip = isInstalled
            ? Lang.Text("Bedrock.Local.DeleteRegistered")
            : Lang.Text("Bedrock.Local.Delete");
        deleteBtn.Click += LocalDelete_Click;
        buttons.Children.Add(deleteBtn);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(iconTile, 0);
        Grid.SetColumn(info, 1);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(iconTile);
        grid.Children.Add(info);
        grid.Children.Add(buttons);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 0, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = grid,
            Cursor = Cursors.Hand
        };
        card.SetResourceReference(Border.BackgroundProperty, "ColorBrush8");
        card.MouseEnter += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "ColorBrush7");
        card.MouseLeave += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "ColorBrush8");
        // 与旧版一致：点击版本实例的空白处直接安装（已安装时为重新安装）
        card.MouseLeftButtonUp += (_, _) => LocalInstall_Click(installBtn, EventArgs.Empty);
        return card;
    }

    /// <summary>
    ///     版本卡片上的小标签。
    /// </summary>
    private static Border CreateChip(string text, string backgroundKey, string foregroundKey,
        Thickness? margin = null)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.Bold
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, foregroundKey);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 2),
            Margin = margin ?? new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label
        };
        chip.SetResourceReference(Border.BackgroundProperty, backgroundKey);
        return chip;
    }

    /// <summary>
    ///     读取解包目录中 AppxManifest 的 Identity 版本号，用于版本卡片的副标题。
    /// </summary>
    private static string? TryReadExtractedIdentityVersion(string versionId)
    {
        var (_, manifestPath) = FindExtractedVersion(versionId);
        if (manifestPath is null) return null;

        try
        {
            var identity = XDocument.Load(manifestPath).Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "Identity");
            return identity?.Attribute("Version")?.Value;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    ///     查找版本解压后的可注册目录。包束会多解一层 inner。
    /// </summary>
    private static (string? Directory, string? Manifest) FindExtractedVersion(string versionId)
    {
        var extractDir = ModBedrockUwp.GetVersionDirectory(Path.Combine(BedrockVersionsDir, "extracted"), versionId);
        var innerDir = Path.Combine(extractDir, "inner");

        var innerManifest = Path.Combine(innerDir, "AppxManifest.xml");
        if (File.Exists(innerManifest)) return (innerDir, innerManifest);

        var manifest = Path.Combine(extractDir, "AppxManifest.xml");
        return File.Exists(manifest) ? (extractDir, manifest) : (null, null);
    }

    /// <summary>
    ///     选择该 GDK 版本的模组加载器：原版不做注入，LeviLamina 注入 mods 目录内的 DLL。
    /// </summary>
    private void LocalLoader_Click(object sender, EventArgs e)
    {
        if (sender is not MyIconButton btn || btn.Tag is not string versionId)
            return;

        var current = ModBedrockLoader.GetLoader(versionId);
        var currentIndex = current switch
        {
            ModBedrockLoader.LeviLamina => 1,
            ModBedrockLoader.BLoader => 2,
            _ => 0
        };
        List<MyMsgCardOption> options =
        [
            new()
            {
                Title = Lang.Text("Bedrock.Loader.Vanilla"),
                Description = Lang.Text("Bedrock.Loader.Vanilla.Description"),
                SvgIcon = "lucide/box",
                Tag = currentIndex == 0 ? Lang.Text("Bedrock.Loader.CurrentTag") : ""
            },
            new()
            {
                Title = Lang.Text("Bedrock.Loader.LeviLamina"),
                Description = Lang.Text("Bedrock.Loader.LeviLamina.Description"),
                SvgIcon = "lucide/puzzle",
                Tag = currentIndex == 1 ? Lang.Text("Bedrock.Loader.CurrentTag") : ""
            },
            new()
            {
                Title = Lang.Text("Bedrock.Loader.BLoader"),
                Description = Lang.Text("Bedrock.Loader.BLoader.Description"),
                SvgIcon = "lucide/boxes",
                Tag = currentIndex == 2 ? Lang.Text("Bedrock.Loader.CurrentTag") : ""
            }
        ];

        var selected = ModMain.MyMsgBoxCardSelect(options, currentIndex,
            Lang.Text("Bedrock.Loader.SelectTitle"),
            Lang.Text("Bedrock.Loader.SelectCaption", versionId),
            button2: Lang.Text("Common.Action.Cancel"));
        if (selected is null) return;

        ModBedrockLoader.SetLoader(versionId, selected switch
        {
            1 => ModBedrockLoader.LeviLamina,
            2 => ModBedrockLoader.BLoader,
            _ => ModBedrockLoader.Vanilla
        });
        RefreshLocalVersions();
    }

    /// <summary>
    ///     启动指定本地版本，并把它记为当前选中版本（之后「启动基岩版」会跟随）。
    /// </summary>
    private void LaunchLocalVersion(string versionId)
    {
        if (_switchingVersion || BedrockAppxDeployment.IsBusy)
        {
            ModBase.Log($"[Bedrock] 上一个版本切换还没结束，忽略本次启动请求（{versionId}）",
                ModBase.LogLevel.Hint,
                userSummary: BedrockAppxDeployment.BusyMessage);
            return;
        }

        // 切版本 / 重新注册可能要十几秒，先立刻把启动浮层顶上来，别让按钮看着没反应
        // 注意：本方法在后台线程执行，操作控件必须切回 UI 线程，否则会抛跨线程异常
        ModBase.Log($"[Bedrock] 准备切换版本 {versionId}（当前线程 {Environment.CurrentManagedThreadId}）",
            ModBase.LogLevel.Debug);
        try
        {
            ModBase.RunInUi(() =>
            {
                if (!_launching)
                    BeginLaunchProgress(Lang.Text("Bedrock.Launching.Switch", versionId));
            }, true);
            ModBase.Log("[Bedrock] 启动浮层已显示", ModBase.LogLevel.Debug);
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 显示启动浮层失败（已忽略，继续启动）：{ex}", ModBase.LogLevel.Debug);
        }

        // GDK 构建（带 MicrosoftGame.Config）直接运行主程序：不注册系统包，也就没有“切换”这回事，
        // 因此不存在切换到一半、启动成旧版本的问题；加载器（LeviLamina / BLoader）也只有这条路才生效
        var portableDir = FindPortableGdkDirectory(versionId);
        if (portableDir is not null)
        {
            ActivateGdkVersion(versionId, portableDir);
            return;
        }

        // 只有 GDK 安装包、还没解包：先解包成便携版
        if (IsGdkVersion(versionId))
        {
            var files = GetPackageFiles(ModBedrockUwp.GetVersionDirectory(BedrockVersionsDir, versionId));
            if (files.Count == 0)
            {
                ModBase.Log($"[Bedrock] 版本 {versionId} 的安装包已被删除，无法解包启动",
                    ModBase.LogLevel.Hint,
                    userSummary: Lang.Text("Bedrock.Local.PackageMissing"));
                AbortLaunch(Lang.Text("Bedrock.Status.LaunchFailed"), Lang.Text("Bedrock.Local.PackageMissing"));
                return;
            }

            // 尚未解包：先解包；因为这次是「启动」触发的，解包完成后要继续启动，而不是停在这里
            StartInstall(files[0], versionId, launchAfterInstall: true);
            return;
        }

        // 已经是当前注册的版本，直接启动
        if (string.Equals(_registeredVersionId, versionId, StringComparison.OrdinalIgnoreCase))
        {
            SelectVersion(versionId);
            LaunchBedrock();
            return;
        }

        _switchingVersion = true;
        LabStatus.Text = Lang.Text("Bedrock.Status.Switching");
        LabDetail.Text = Lang.Text("Bedrock.Status.SwitchingDetail", versionId);
        RefreshLaunchAvailability();

        Task.Run(() =>
        {
            string? installedPath = null;
            Exception? error = null;
            long? switchGeneration = null;
            try
            {
                using var deployment = BedrockAppxDeployment.Reserve(ShowDelayedDeployment);
                switchGeneration = deployment.Generation;
                ModBase.Log($"[Bedrock] 正在切换到版本 {versionId}", ModBase.LogLevel.Normal);

                // 切换注册前先结束正在运行的基岩版
                ModBedrockUwp.StopMinecraftProcesses();

                var (targetDir, manifestPath) = FindExtractedVersion(versionId);
                if (manifestPath is null)
                {
                    // 用户自己解包到 versions\<版本> 的目录：里面有 AppxManifest 就直接注册它
                    var directDir = ModBedrockUwp.GetVersionDirectory(BedrockVersionsDir, versionId);
                    var directManifest = Path.Combine(directDir, "AppxManifest.xml");
                    if (File.Exists(directManifest))
                    {
                        targetDir = directDir;
                        manifestPath = directManifest;
                    }
                }

                string? registrationError = null;
                if (manifestPath is not null)
                {
                    var result = BedrockAppxDeployment.Register(manifestPath);

                    // 系统里已经装了更高版本的基岩版时，Windows 会拒绝降级注册（0x80073D06）。
                    // 解包目录本身是完好的，保留存档卸载掉那个更高版本再注册，才能真正切到目标版本；
                    // 否则会一路掉到「重新安装」，而安装包多半早已被清理，最后报成安装包缺失。
                    if (result.NewerVersionInstalled)
                    {
                        ModBase.Log($"[Bedrock] 已安装更高版本的基岩版，保留数据卸载后重新注册 {versionId}",
                            ModBase.LogLevel.Normal,
                            userSummary: Lang.Text("Bedrock.Launching.Downgrade", versionId));
                        ModBedrockUwp.UninstallPreservingData();
                        result = BedrockAppxDeployment.Register(manifestPath);
                    }

                    // 注册命令没报错也不代表真的切过去了：系统里可能仍指向商店版或其它目录。
                    // 但查询本身可能失败或返回看不懂的内容，只有明确查到“指向别处”才回退重装，
                    // 否则会把一次成功的切换误判成失败（本次 1.21.113 就是这么被挡住的）
                    if (!result.Succeeded)
                    {
                        registrationError = result.Error;
                        ModBase.Log($"[Bedrock] 注册 {versionId} 失败，改为重新安装: {result.Error}",
                            ModBase.LogLevel.Normal);
                        targetDir = null;
                    }
                    else
                    {
                        var registered = VerifyRegisteredTarget(targetDir);
                        if (registered == false)
                        {
                            ModBase.Log($"[Bedrock] 注册命令已执行，但系统里注册的基岩版并未指向 {targetDir}",
                                ModBase.LogLevel.Normal);
                            targetDir = null;
                        }
                        else if (registered is null)
                        {
                            ModBase.Log("[Bedrock] 无法确认注册位置，按注册成功继续启动", ModBase.LogLevel.Normal);
                        }
                    }
                }

                if (targetDir is null)
                {
                    // 解压目录缺失或被清理：用已下载的安装包重新解压并注册
                    var files = GetPackageFiles(ModBedrockUwp.GetVersionDirectory(BedrockVersionsDir, versionId));
                    if (files.Count == 0)
                        throw new InvalidOperationException(registrationError ?? Lang.Text("Bedrock.Local.SwitchFailed", versionId));
                    InstallWithRegister(files[0], versionId);
                    (targetDir, _) = FindExtractedVersion(versionId);
                    if (targetDir is null || VerifyRegisteredTarget(targetDir) == false)
                        throw new InvalidOperationException(Lang.Text("Bedrock.Local.SwitchFailed", versionId));
                }

                installedPath = targetDir;
                var package = ModBedrockUwp.ReadDirectoryManifest(targetDir);
                ModBase.Log(
                    package is null
                        ? $"[Bedrock] 已切换到版本 {versionId}"
                        : $"[Bedrock] 已切换到版本 {versionId}（{package.Value.Name} {package.Value.Version}）",
                    ModBase.LogLevel.Normal);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            ModBase.RunInUi(() =>
            {
                _switchingVersion = false;
                RefreshLaunchAvailability();

                // UI 回调可能排在另一个界面的切换之后，不能再发布旧版本或启动它。
                if (error is null && switchGeneration is { } generation && !BedrockAppxDeployment.IsCurrent(generation))
                {
                    AbortLaunch(Lang.Text("Bedrock.Status.LaunchFailed"), BedrockAppxDeployment.BusyMessage);
                    DetectBedrockInstallation();
                    return;
                }

                if (error is not null)
                {
                    if (error is BedrockAppxDeployment.DeploymentTimeoutException) InvalidateRegistration();
                    ModBase.Log(error, $"切换到基岩版 {versionId} 失败",
                        ModBase.LogLevel.Feedback,
                        userSummary: Lang.Text("Bedrock.Launch.Error"));
                    AbortLaunch(Lang.Text("Bedrock.Status.LaunchFailed"), error.Message);
                    if (error is BedrockAppxDeployment.DeploymentTimeoutException) DetectBedrockInstallation();
                    RefreshLocalVersions();
                    return;
                }

                IsBedrockInstalled = true;
                BedrockInstallPath = installedPath;
                BedrockVersion = versionId;
                _isStorePackage = false;
                // 刚刚注册的是 UWP 包，不能再按 GDK 便携版直接跑主程序
                _isGdkPortable = false;
                _registeredVersionId = versionId;
                BtnUpdate.Visibility = Visibility.Collapsed;
                SelectVersion(versionId);
                RefreshLocalVersions();
                // 左侧状态栏也同步显示切换后的版本
                ModMain.frmBedrockLeft?.RefreshStatus();
                ReleaseLaunchGate();
                LaunchBedrock();
            });
        });
    }

    /// <summary>
    ///     确认系统里注册的基岩版是否指向这个解包目录。
    ///     返回 true 已指向该目录，false 明确指向别处，null 无法确认（查询失败或输出看不懂）。
    /// </summary>
    private static bool? VerifyRegisteredTarget(string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return false;

        var identity = ModBedrockUwp.ReadDirectoryManifest(directory)?.Name;
        if (string.IsNullOrEmpty(identity)) return null;

        try
        {
            return ModBedrockRegistration.IsRegisteredFromDirectory(identity, directory);
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 校验注册位置失败（按未确认处理）: {ex.Message}", ModBase.LogLevel.Normal);
            return null;
        }
    }

    /// <summary>
    ///     将启动目标切换为 GDK 便携版并直接启动。不触碰系统包注册，因此其他版本仍可继续运行。
    /// </summary>
    private void ActivateGdkVersion(string versionId, string extractDir)
    {
        IsBedrockInstalled = true;
        BedrockInstallPath = extractDir;
        BedrockVersion = versionId;
        _isStorePackage = false;
        _isGdkPortable = true;
        BtnUpdate.Visibility = Visibility.Collapsed;
        ShapeStatusDot.Fill = (Brush)FindResource("ColorBrush3");
        LabVersion.Text = Lang.Text("Bedrock.Status.Version", versionId);
        SelectVersion(versionId);
        RefreshLocalVersions();
        ModMain.frmBedrockLeft?.RefreshStatus();
        ReleaseLaunchGate();
        LaunchBedrock();
    }

    /// <summary>记住选中的版本，重启启动器后「启动基岩版」仍会跟随它。</summary>
    private void SelectVersion(string versionId)
    {
        Config.Launch.BedrockSelectedVersion = versionId;
    }

    private void LocalInstall_Click(object sender, EventArgs e)
    {
        if (sender is not MyIconButton btn || btn.Tag is not string versionId)
            return;

        if (_installingVersions.Contains(versionId))
            return;

        var dir = ModBedrockUwp.GetVersionDirectory(BedrockVersionsDir, versionId);
        var allFiles = GetPackageFiles(dir);
        if (allFiles.Count == 0) return;

        StartInstall(allFiles[0], versionId);
    }

    private void StartInstall(string filePath, string versionId, bool launchAfterInstall = false)
    {
        if (BedrockAppxDeployment.IsBusy)
        {
            var message = BedrockAppxDeployment.BusyMessage;
            ModBase.Log("[Bedrock] " + message, ModBase.LogLevel.Hint, userSummary: message);
            if (launchAfterInstall) AbortLaunch(Lang.Text("Bedrock.Status.LaunchFailed"), message);
            return;
        }
        if (_installingVersions.Contains(versionId))
            return;

        // GDK 版是加密的 .msixvc，不能侧载注册，改为解密解包成便携版
        if (ModBedrockGdk.IsGdkPackage(filePath))
        {
            StartInstallGdk(filePath, versionId, launchAfterInstall);
            return;
        }

        // 商店版是「已打包」版本，未打包的旧版本无法覆盖注册（0x80073CFB）。
        // 先备份应用数据再完整卸载，安装完成后恢复；开发者注册版则可以直接覆盖注册。
        var migrateStore = false;
        if (ModBedrockUwp.GetInstalledPackage() is not null &&
            string.Equals(ModBedrockUwp.GetInstalledSignatureKind(), "Store", StringComparison.OrdinalIgnoreCase))
        {
            if (ModMain.MyMsgBox(Lang.Text("Bedrock.Install.StoreMigrate.Message"),
                    Lang.Text("Bedrock.Install.StoreMigrate.Title"),
                    Lang.Text("Bedrock.Install.StoreMigrate.Continue"),
                    Lang.Text("Common.Action.Cancel"), isWarn: true) != 1)
                return;
            migrateStore = true;
        }

        _installingVersions.Add(versionId);
        RefreshLaunchAvailability();
        RefreshLocalVersions();

        LabStatus.Text = Lang.Text("Bedrock.Install.Installing");
        LabDetail.Text = Lang.Text("Bedrock.Install.InstallingVersion", versionId);

        InstallBedrockPackage(filePath, versionId, migrateStore);
    }

    /// <summary>
    ///     GDK 版安装：解包 .msixvc 到独立目录后直接可运行，不做系统包注册。
    /// </summary>
    private void StartInstallGdk(string filePath, string versionId, bool launchAfterInstall = false)
    {
        if (_installingVersions.Contains(versionId))
            return;

        // 构建未内置 CIK 时直接提示，避免先结束进程、清空目录再抛出异常
        if (!ModBedrockGdk.HasContentKey(filePath))
        {
            ModBase.Log($"[Bedrock] 当前构建未内置 GDK 内容密钥（CIK），无法解包: {filePath}",
                ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Bedrock.Gdk.CikMissing"));
            LabStatus.Text = Lang.Text("Bedrock.Install.Failed");
            LabDetail.Text = Lang.Text("Bedrock.Gdk.CikMissing");
            if (launchAfterInstall) AbortLaunch(Lang.Text("Bedrock.Install.Failed"), Lang.Text("Bedrock.Gdk.CikMissing"));
            return;
        }

        _installingVersions.Add(versionId);
        RefreshLaunchAvailability();
        RefreshLocalVersions();

        LabStatus.Text = Lang.Text("Bedrock.Gdk.Extracting");
        LabDetail.Text = Lang.Text("Bedrock.Gdk.ExtractingDetail", versionId);

        InstallGdkPackage(filePath, versionId, launchAfterInstall);
    }

    private void InstallGdkPackage(string filePath, string versionId, bool launchAfterInstall = false)
    {
        Task.Run(() =>
        {
            Action? completed = null;
            try
            {
                string extractDir;
                long generation;
                using (var deployment = BedrockAppxDeployment.Reserve())
                {
                    generation = deployment.Generation;
                    ModBase.Log($"[Bedrock] 开始解包 GDK 版本: {filePath}", ModBase.LogLevel.Normal);

                    // 事务式安装：先解包到临时目录并校验主程序，再整体替换目标目录；
                    // 旧版本会备份保留，mods/preload 等用户数据会迁移过去，失败时回滚，不会留下半成品
                    var lastPercent = -1;
                    extractDir = ModBedrockInstall.InstallGdk(filePath, BedrockVersionsDir, versionId,
                        (_, index, total) =>
                        {
                            if (total <= 0) return;
                            var percent = index * 100 / total;
                            if (percent == lastPercent) return;
                            lastPercent = percent;
                            ModBase.RunInUi(() => LabDetail.Text =
                                Lang.Text("Bedrock.Gdk.ExtractingFile", versionId, percent));
                        });
                }

                ModBase.Log($"[Bedrock] GDK 版本已解包: {versionId}",
                    ModBase.LogLevel.Normal,
                    userSummary: Lang.Text("Bedrock.Gdk.ExtractSuccessSummary", versionId));

                completed = () =>
                {
                    if (!BedrockAppxDeployment.IsCurrent(generation))
                    {
                        if (launchAfterInstall) AbortLaunch(Lang.Text("Bedrock.Status.LaunchFailed"), BedrockAppxDeployment.BusyMessage);
                        DetectBedrockInstallation();
                        return;
                    }
                    if (launchAfterInstall)
                    {
                        // 这次是「启动」触发的安装，解包完成后直接接着启动，不用再点一次
                        ActivateGdkVersion(versionId, extractDir);
                        return;
                    }

                    IsBedrockInstalled = true;
                    BedrockInstallPath = extractDir;
                    BedrockVersion = versionId;
                    _isStorePackage = false;
                    _isGdkPortable = true;
                    BtnUpdate.Visibility = Visibility.Collapsed;
                    ShapeStatusDot.Fill = (Brush)FindResource("ColorBrush3");
                    LabStatus.Text = Lang.Text("Bedrock.Gdk.Extracted");
                    LabDetail.Text = Lang.Text("Bedrock.Status.CopyPathHint");
                    LabVersion.Text = Lang.Text("Bedrock.Status.Version", versionId);
                    BtnLaunch.Text = Lang.Text("Bedrock.Action.Launch");
                    RefreshLocalVersions();
                    ModMain.frmBedrockLeft?.RefreshStatus();
                };
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "GDK 版本解包失败",
                    ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Bedrock.Gdk.ExtractFailed", versionId, ex.Message));

                completed = () =>
                {
                    LabStatus.Text = Lang.Text("Bedrock.Install.Failed");
                    LabDetail.Text = Lang.Text("Bedrock.Install.FailedHint", filePath);
                    if (launchAfterInstall) AbortLaunch(Lang.Text("Bedrock.Install.Failed"), ex.Message);
                };
            }
            finally
            {
                ModBase.RunInUi(() =>
                {
                    _installingVersions.Remove(versionId);
                    // 连续启动必须在自己的安装任务移除后执行，其他任务仍参与按钮状态判断。
                    RefreshLaunchAvailability();
                    completed?.Invoke();
                    RefreshLocalVersions();
                });
            }
        });
    }

    private void LocalOpenFolder_Click(object sender, EventArgs e)
    {
        if (sender is not MyIconButton button || button.Tag is not string versionId)
            return;

        try
        {
            var folder = ModBedrockInstance.GetInstanceFolder(BedrockVersionsDir, versionId);
            if (!Directory.Exists(folder))
                throw new DirectoryNotFoundException(folder);

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{folder}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "打开基岩版实例目录失败", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.Local.OpenFolderFailed", ex.Message), HintType.Error);
        }
    }

    private void LocalRename_Click(object sender, EventArgs e)
    {
        if (sender is not MyIconButton button || button.Tag is not string versionId)
            return;

        var current = ModBedrockInstance.GetDisplayName(BedrockVersionsDir, versionId);
        var input = ModMain.MyMsgBoxInput(
            Lang.Text("Bedrock.Local.RenameTitle"),
            Lang.Text("Bedrock.Local.RenameMessage"),
            current,
            hintText: Lang.Text("Bedrock.Local.RenameHint"),
            button1: Lang.Text("Common.Action.Confirm"),
            button2: Lang.Text("Common.Action.Cancel"));
        if (input is null) return;

        var name = input.Trim();
        if (name.Length == 0 || name.Length > 32 || name.Any(char.IsControl))
        {
            HintService.Hint(Lang.Text("Bedrock.Local.RenameInvalid"), HintType.Error);
            return;
        }

        try
        {
            ModBedrockInstance.SetDisplayName(BedrockVersionsDir, versionId, name);
            RefreshLocalVersions();
            ModBase.Log($"[Bedrock] 实例 {versionId} 显示名改为 {name}", ModBase.LogLevel.Normal,
                userSummary: Lang.Text("Bedrock.Local.Renamed", name));
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "重命名基岩版实例失败", ModBase.LogLevel.Hint);
            HintService.Hint(Lang.Text("Bedrock.Local.RenameFailed", ex.Message), HintType.Error);
        }
    }

    private void LocalCopy_Click(object sender, EventArgs e)
    {
        if (sender is not MyIconButton button || button.Tag is not string versionId)
            return;
        if (_installingVersions.Contains(versionId)) return;

        if (ModBedrockIsolation.IsAnyGameRunning())
        {
            HintService.Hint(Lang.Text("Bedrock.Local.RunningHint"), HintType.Error);
            return;
        }

        var displayName = ModBedrockInstance.GetDisplayName(BedrockVersionsDir, versionId);
        if (ModMain.MyMsgBox(
                Lang.Text("Bedrock.Local.CopyConfirmMessage", displayName),
                Lang.Text("Bedrock.Local.CopyConfirmTitle"),
                Lang.Text("Bedrock.Local.CopyConfirmButton"),
                Lang.Text("Common.Action.Cancel")) != 1)
            return;

        var newVersionId = ModBedrockInstance.CreateCopyId(BedrockVersionsDir, versionId);
        if (!_installingVersions.Add(newVersionId)) return;
        RefreshLaunchAvailability();
        LabStatus.Text = Lang.Text("Bedrock.Local.Copying");
        LabDetail.Text = Lang.Text("Bedrock.Local.CopyingDetail", displayName);

        Task.Run(() =>
        {
            try
            {
                ModBedrockInstance.CopyPortableInstance(BedrockVersionsDir, versionId, newVersionId,
                    text => ModBase.RunInUi(() => LabDetail.Text = text));
                ModBedrockLoader.SetLoader(newVersionId, ModBedrockLoader.GetLoader(versionId));

                ModBase.Log($"[Bedrock] 已复制实例: {versionId} -> {newVersionId}",
                    ModBase.LogLevel.Normal,
                    userSummary: Lang.Text("Bedrock.Local.Copied", newVersionId));
                ModBase.RunInUi(() =>
                {
                    LabStatus.Text = Lang.Text("Bedrock.Local.Copied", newVersionId);
                    LabDetail.Text = Lang.Text("Bedrock.Local.CopiedDetail", newVersionId);
                });
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "复制基岩版实例失败",
                    ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Bedrock.Local.CopyFailed", ex.Message));
                ModBase.RunInUi(() =>
                {
                    LabStatus.Text = Lang.Text("Bedrock.Local.CopyFailed", ex.Message);
                    LabDetail.Text = "";
                });
            }
            finally
            {
                ModBase.RunInUi(() =>
                {
                    _installingVersions.Remove(newVersionId);
                    RefreshLaunchAvailability();
                    RefreshLocalVersions();
                });
            }
        });
    }

    private void LocalDelete_Click(object sender, EventArgs e)
    {
        if (sender is not MyIconButton btn || btn.Tag is not string versionId)
            return;

        if (_installingVersions.Contains(versionId) || !BedrockAppxDeployment.TrySnapshot(out var generation))
        {
            var message = BedrockAppxDeployment.BusyMessage;
            ModBase.Log("[Bedrock] " + message, ModBase.LogLevel.Hint, userSummary: message);
            return;
        }
        var packageDir = ModBedrockUwp.GetVersionDirectory(BedrockVersionsDir, versionId);
        var extractDir = ModBedrockUwp.GetVersionDirectory(
            Path.Combine(BedrockVersionsDir, "extracted"), versionId);
        var isRegistered = string.Equals(_registeredVersionId, versionId, StringComparison.OrdinalIgnoreCase);
        var isGdk = IsGdkVersion(versionId);

        var displayName = ModBedrockInstance.GetDisplayName(BedrockVersionsDir, versionId);
        if (ModMain.MyMsgBox(
                Lang.Text("Bedrock.Local.DeleteConfirmMessage", displayName),
                Lang.Text("Bedrock.Local.DeleteConfirmTitle"),
                Lang.Text("Bedrock.Local.DeleteConfirmButton"),
                Lang.Text("Common.Action.Cancel"), isWarn: true) != 1)
            return;

        Task.Run(() =>
        {
            try
            {
                // 确认框打开期间可能已切换版本，不能根据旧状态卸载现在注册的包。
                using var deployment = BedrockAppxDeployment.Reserve(expectedGeneration: generation);
                if (ModBedrockIsolation.IsAnyGameRunning())
                    throw new InvalidOperationException(Lang.Text("Bedrock.Local.RunningHint"));

                // GDK 便携版可能以开发模式注册过；只注销身份与目录都匹配的注册，避免误删商店版或其它版本
                if (isGdk)
                    ModBedrockRegistration.UnregisterPortable(extractDir);
                // 正在使用的 UWP 版本要先卸载，否则删除目录后会留下失效的包注册
                else if (isRegistered)
                    ModBedrockUwp.UninstallPreservingData();

                if (Directory.Exists(packageDir))
                    Directory.Delete(packageDir, true);
                if (Directory.Exists(extractDir))
                    Directory.Delete(extractDir, true);

                ModBase.Log($"[Bedrock] 已删除本地版本: {versionId}",
                    ModBase.LogLevel.Normal,
                    userSummary: Lang.Text("Bedrock.Local.Deleted", versionId));
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "删除本地版本失败",
                    ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Bedrock.Local.DeleteFailed", ex.Message));
                return;
            }

            ModBase.RunInUi(() =>
            {
                if (isRegistered)
                {
                    IsBedrockInstalled = false;
                    BedrockInstallPath = null;
                    BedrockVersion = null;
                    _isGdkPortable = false;
                    DetectBedrockInstallation();
                }
                else
                {
                    RefreshLocalVersions();
                }
            });
        });
    }

    /// <summary>
    ///     导入手动下载的旧版本安装包：读取包内 Identity 版本号 → 复制到版本目录 → 直接开始安装。
    /// </summary>
    private void ImportPackage_Click(object sender, MouseButtonEventArgs e) => ImportPackage();

    private void ImportModpack_Click(object sender, MouseButtonEventArgs e) => ImportModpackV2();

    /// <summary>导入安装包到当前数据目录；右侧按钮与左侧「实例选择」页共用同一条流程。</summary>
    public void ImportPackage()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Lang.Text("Bedrock.Import.DialogTitle"),
            Filter = Lang.Text("Bedrock.Import.Filter"),
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;

        var sourcePath = dialog.FileName;

        LabStatus.Text = Lang.Text("Bedrock.Import.Importing");
        LabDetail.Text = Path.GetFileName(sourcePath);
        BtnImport.IsEnabled = false;

        Task.Run(() =>
        {
            try
            {
                var identityVersion = TryReadPackageIdentityVersion(sourcePath);
                var versionId = ResolveImportedVersionId(identityVersion, sourcePath);

                var destDir = ModBedrockUwp.GetVersionDirectory(BedrockVersionsDir, versionId);
                Directory.CreateDirectory(destDir);
                var destPath = Path.Combine(destDir, Path.GetFileName(sourcePath));
                if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath),
                        StringComparison.OrdinalIgnoreCase))
                    File.Copy(sourcePath, destPath, true);

                ModBase.Log($"[Bedrock] 已导入安装包: {versionId} -> {destPath}",
                    ModBase.LogLevel.Normal,
                    userSummary: Lang.Text("Bedrock.Import.Success", versionId));

                ModBase.RunInUi(() =>
                {
                    RefreshLocalVersions();
                    StartInstall(destPath, versionId);
                });
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "导入基岩版安装包失败",
                    ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Bedrock.Import.FailedWithMessage", ex.Message));
                ModBase.RunInUi(() =>
                {
                    LabStatus.Text = Lang.Text("Bedrock.Import.Failed");
                    LabDetail.Text = ex.Message;
                });
            }
            finally
            {
                ModBase.RunInUi(() => BtnImport.IsEnabled = true);
            }
        });
    }

    /// <summary>
    ///     导入 Round Studio 基岩版整合包规范 v2（.mcpint / .zip）。
    ///     自动下载基岩版、安装 LeviLamina（含 ll.mods 时）、拉取缺失模组本体并铺放内容与资源包。
    /// </summary>
    public void ImportModpackV2()
    {
        if (_preparingModpack || _installingVersions.Count > 0) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Lang.Text("Bedrock.Modpack.DialogTitle"),
            Filter = Lang.Text("Bedrock.Modpack.Filter"),
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        _ = ImportModpackV2Async(dialog.FileName);
    }

    internal async Task ImportModpackV2Async(string sourcePath)
    {
        if (_preparingModpack || _installingVersions.Count > 0) return;

        _preparingModpack = true;
        try
        {
            await StartModpackImportAsync(sourcePath);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "准备导入基岩版整合包失败", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Bedrock.Modpack.Failed", ex.Message));
        }
        finally
        {
            _preparingModpack = false;
        }
    }

    private async Task StartModpackImportAsync(string sourcePath)
    {
        var (pack, parseError) = await Task.Run(() =>
        {
            var info = BedrockModpackV2.ReadPackJson(sourcePath, out var error);
            return (info, error);
        });
        if (pack is null)
        {
            ModMain.MyMsgBox(Lang.Text("Bedrock.Modpack.NotV2", parseError ?? ""),
                Lang.Text("Bedrock.Import.Failed"));
            return;
        }

        if (pack.AskLicence)
        {
            var authors = string.Join("、", pack.Authors.Select(author => author.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name)));
            if (ModMain.MyMsgBox(Lang.Text("Bedrock.Modpack.LicencePrompt", pack.Name,
                    string.IsNullOrWhiteSpace(authors) ? "-" : authors),
                    Lang.Text("Bedrock.Modpack.LicenceTitle"),
                    Lang.Text("Common.Action.Confirm"), Lang.Text("Common.Action.Cancel")) != 1)
                return;
        }

        var modManifest = await Task.Run(() => BedrockModpackV2.ReadModManifest(sourcePath));
        ModDownload.dlBedrockChannelListLoader.Start();
        var waitDeadline = DateTime.UtcNow.AddSeconds(45);
        while (ModDownload.cachedBedrockRawData is null && DateTime.UtcNow < waitDeadline)
            await Task.Delay(300);

        var versionKey = BedrockModpackV2.MatchVersionKey(pack.VersionStr,
            ModDownload.cachedBedrockRawData, out var nearest);
        if (versionKey is null)
        {
            ModMain.MyMsgBox(Lang.Text("Bedrock.Modpack.VersionMissing", pack.VersionStr,
                    string.IsNullOrWhiteSpace(nearest) ? "-" : nearest),
                Lang.Text("Bedrock.Import.Failed"));
            return;
        }

        var buildType = pack.BuildType.Equals("GDK", StringComparison.OrdinalIgnoreCase) ? "GDK" : "UWP";
        var actualBuildType = ModDownload.GetBedrockBuildType(versionKey);
        if (!string.Equals(actualBuildType, buildType, StringComparison.OrdinalIgnoreCase))
        {
            ModMain.MyMsgBox(Lang.Text("Bedrock.Modpack.BuildTypeMismatch", pack.VersionStr, buildType,
                    actualBuildType), Lang.Text("Bedrock.Import.Failed"));
            return;
        }

        var urls = await ModDownload.GetBedrockDownloadUrlsAsync(versionKey);
        if (urls is null || urls.Value.Urls.Count == 0)
        {
            ModMain.MyMsgBox(Lang.Text("Bedrock.Modpack.PackageMissing", versionKey),
                Lang.Text("Bedrock.Import.Failed"));
            return;
        }

        var safeName = new string(pack.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray())
            .Trim();
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "Modpack";
        if (safeName.Length > 32) safeName = safeName.Substring(0, 32);
        var versionId = $"{safeName} [{versionKey}]";
        var needsLevi = modManifest.LlmMods.Count > 0 || modManifest.CoreLeviLaminaVersion is not null ||
                        !string.IsNullOrWhiteSpace(modManifest.MinLeviLaminaVersion);

        var saveDir = ModBedrockUwp.GetVersionDirectory(BedrockVersionsDir, versionKey);
        try
        {
            Directory.CreateDirectory(saveDir);
        }
        catch (UnauthorizedAccessException ex)
        {
            ModBase.Log(ex, "无法创建基岩版整合包的下载目录", ModBase.LogLevel.Debug);
            ModMain.MyMsgBox(Lang.Text("Bedrock.Modpack.TargetAccessDenied", saveDir),
                Lang.Text("Bedrock.Import.Failed"));
            return;
        }
        var extension = buildType == "GDK" ? ".msixvc" : ".appx";
        var packagePath = Path.Combine(saveDir, "Minecraft_Bedrock_" + versionKey + extension);
        if (_installingVersions.Count > 0) return;
        var download = BedrockDownload.CreatePackage(urls.Value.Urls, packagePath, urls.Value.Md5);
        var downloadTask = new LoaderDownload(Lang.Text("Bedrock.Modpack.DownloadingVersion", versionKey),
            new List<DownloadFile> { download }) { ProgressWeight = 3 };
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        string? loaderIssue = null;
        // 取消会先让任务变为终态。安装线程仍持有实例时，必须等它退出再解锁。
        int installState = 0;
        bool finished = false;

        void FinishImport()
        {
            if (finished) return;
            finished = true;
            cancellation.Dispose();
            _installingVersions.Remove(versionId);
            BtnImport.IsEnabled = true;
            RefreshLaunchAvailability();
            RefreshLocalVersions();
        }

        ModLoader.LoaderTask<string, string> CreateStage(string title, string description, double weight,
            bool showPercentage, Action<ModLoader.LoaderTask<string, string>> run)
        {
            return new ModLoader.LoaderTask<string, string>(title, task =>
            {
                if (Interlocked.CompareExchange(ref installState, 1, 0) != 0) return;

                try
                {
                    token.ThrowIfCancellationRequested();
                    ModBase.RunInUi(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        LabStatus.Text = title;
                        LabDetail.Text = description;
                    });
                    task.output = task.input;
                    run(task);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw new ModBase.CancelledException();
                }
                finally
                {
                    Interlocked.CompareExchange(ref installState, 0, 1);
                    if (token.IsCancellationRequested) ModBase.RunInUi(FinishImport);
                }
            }) { ProgressWeight = weight, ShowProgressPercentage = showPercentage, Progress = 0 };
        }

        var installGame = CreateStage(Lang.Text("Bedrock.Modpack.InstallingGame", versionKey), versionId, 0.45,
            buildType == "GDK", task =>
            {
                ModBase.Log($"[Bedrock] 已下载基岩版 {versionKey}，开始安装整合包 {pack.Name}");
                if (buildType == "GDK")
                {
                    using var deployment = BedrockAppxDeployment.Reserve();
                    task.output = ModBedrockInstall.InstallGdk(packagePath, BedrockVersionsDir, versionId,
                        (_, done, total) =>
                        {
                            if (total > 0) task.Progress = Math.Clamp((double)done / total, 0, 1);
                        }, token);
                }
                else
                {
                    ModBedrockUwp.EnsureDependenciesAsync(packagePath).GetAwaiter().GetResult();
                    token.ThrowIfCancellationRequested();
                    InstallWithRegister(packagePath, versionId);
                    task.output = ModBedrockUwp.GetVersionDirectory(Path.Combine(BedrockVersionsDir, "extracted"), versionId);
                }
            });

        var stages = new List<ModLoader.LoaderBase> { downloadTask, installGame };
        if (needsLevi && buildType == "GDK")
        {
            stages.Add(CreateStage(Lang.Text("Bedrock.Modpack.InstallingLoader"), pack.Name, 0.2, false, task =>
            {
                try
                {
                    var installedLevi = ModBedrockLeviLamina.EnsureInstalled(task.input, pack.VersionStr, token);
                    ModBase.Log($"[Bedrock] 整合包 LeviLamina 已就绪：{installedLevi}", ModBase.LogLevel.Normal);
                    ModBedrockLoader.SetLoader(versionId, ModBedrockLoader.LeviLamina);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    loaderIssue = ex.Message;
                    task.CompletionWarning = ex.Message;
                    ModBase.Log(ex, "整合包安装 LeviLamina 失败", ModBase.LogLevel.Debug);
                }
            }));
        }
        else if (needsLevi)
        {
            loaderIssue = Lang.Text("Bedrock.Modpack.LoaderRequiresGdk");
        }

        var fetched = 0;
        if (modManifest.LlmMods.Count > 0 || modManifest.DllMods.Count > 0)
        {
            stages.Add(CreateStage(Lang.Text("Bedrock.Modpack.InstallingFiles"), pack.Name, 0.15, false, task =>
            {
                fetched = BedrockModpackV2.InstallMissingMods(modManifest, task.input, pack.VersionStr,
                    msg => ModBase.RunInUi(() =>
                    {
                        if (!token.IsCancellationRequested) LabDetail.Text = msg;
                    }), token);
            }));
        }

        stages.Add(CreateStage(Lang.Text("Bedrock.Modpack.Extracting"), pack.Name, 0.2, true, task =>
        {
            var extractDir = task.input;
            var worldsRoot = BedrockModpackV2.GetWorldsRoot(versionId);
            var (mods, packs, worlds) = BedrockModpackV2.ExtractContents(sourcePath, extractDir, worldsRoot,
                progress => task.Progress = progress, token);
            token.ThrowIfCancellationRequested();
            BedrockInstanceIcon.CopyPackIcon(sourcePath, versionId);

            ModBase.Log(
                $"[Bedrock] 整合包铺放完成：模组文件 {mods}（补拉 {fetched}）、包 {packs}、存档 {worlds}，目录 {extractDir}",
                ModBase.LogLevel.Normal);

            ModBase.RunInUiWait(() =>
            {
                token.ThrowIfCancellationRequested();
                if (buildType == "GDK")
                {
                    IsBedrockInstalled = true;
                    BedrockInstallPath = extractDir;
                    BedrockVersion = versionId;
                    _isStorePackage = false;
                    _isGdkPortable = true;
                    SelectVersion(versionId);
                    LabVersion.Text = Lang.Text("Bedrock.Status.Version", versionId);
                }
                else
                {
                    BedrockVersion = versionId;
                    Config.Launch.BedrockSelectedVersion = versionId;
                    SelectVersion(versionId);
                }
                BtnLaunch.Text = Lang.Text("Bedrock.Action.Launch");
                RefreshLocalVersions();
                ModMain.frmBedrockLeft?.RefreshStatus();
                ReleaseLaunchGate();
                var completed = Lang.Text(loaderIssue is null ? "Bedrock.Modpack.Success" : "Bedrock.Modpack.MissingLoader",
                    pack.Name);
                LabStatus.Text = completed;
                LabDetail.Text = loaderIssue ?? extractDir;
            });
        }));

        var combo = new ModLoader.LoaderCombo<string>(Lang.Text("Bedrock.Modpack.TaskName", pack.Name), stages);
        combo.OnStateChangedUi += (_, state, _) =>
        {
            if (finished) return;
            switch (state)
            {
                case ModBase.LoadState.Failed:
                    var failure = downloadTask.State == ModBase.LoadState.Failed
                        ? Lang.Text("Bedrock.Modpack.DownloadFailed", versionKey)
                        : Lang.Text("Bedrock.Modpack.Failed", combo.Error?.Message ?? "");
                    LabStatus.Text = Lang.Text("Bedrock.Import.Failed");
                    LabDetail.Text = failure;
                    HintService.Hint(failure, HintType.Error);
                    break;
                case ModBase.LoadState.Aborted:
                    cancellation.Cancel();
                    LabStatus.Text = Lang.Text("Bedrock.Modpack.Cancelled", pack.Name);
                    LabDetail.Text = "";
                    if (Interlocked.Exchange(ref installState, 2) == 1) return;
                    break;
                case ModBase.LoadState.Finished:
                    RefreshLocalVersions();
                    HintService.Hint(LabStatus.Text, loaderIssue is null ? HintType.Success : HintType.Warning);
                    break;
                default:
                    return;
            }

            FinishImport();
        };

        _installingVersions.Add(versionId);
        try
        {
            LabStatus.Text = Lang.Text("Bedrock.Modpack.Installing", pack.Name);
            LabDetail.Text = Lang.Text("Bedrock.Modpack.DownloadingVersion", versionKey);
            BtnImport.IsEnabled = false;
            RefreshLaunchAvailability();
            ModLoader.LoaderTaskbarAdd(combo);
            combo.Start();
        }
        catch
        {
            FinishImport();
            throw;
        }
    }

    /// <summary>
    ///     从安装包（或包束）的清单中读取 Identity 的 Version。
    /// </summary>
    private static string? TryReadPackageIdentityVersion(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            foreach (var manifestName in new[] { "AppxManifest.xml", "AppxBundleManifest.xml" })
            {
                var entry = archive.GetEntry(manifestName);
                if (entry is null) continue;

                using var stream = entry.Open();
                var doc = XDocument.Load(stream);
                var identity = doc.Root?.Elements()
                    .FirstOrDefault(element => element.Name.LocalName == "Identity");
                var version = identity?.Attribute("Version")?.Value;
                if (!string.IsNullOrEmpty(version)) return version;
            }
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 读取安装包版本信息失败: {ex.Message}", ModBase.LogLevel.Normal);
        }

        return null;
    }

    /// <summary>
    ///     用安装包的 Identity 版本号匹配 mcappx 的版本数据，得到可读的版本名。
    ///     匹配失败时退回 Identity 版本号或文件名。
    /// </summary>
    private string ResolveImportedVersionId(string? identityVersion, string sourcePath)
    {
        if (!string.IsNullOrEmpty(identityVersion))
        {
            var normalized = identityVersion.Trim();
            // Identity 固定为四段，mcappx 的 ID 省略了末尾的 .0
            if (normalized.Split('.').Length == 4 && normalized.EndsWith(".0", StringComparison.Ordinal))
                normalized = normalized[..^2];

            if (_versionCache is not null)
            {
                foreach (var node in _versionCache)
                {
                    if (node is not JsonObject version) continue;
                    if (string.Equals((string)version["packageVersion"], normalized,
                            StringComparison.OrdinalIgnoreCase))
                        return (string)version["id"] ?? normalized;
                }
            }

            return normalized;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            Path.GetFileNameWithoutExtension(sourcePath), @"\d+\.\d+(?:\.\d+)?");
        return match.Success ? match.Value : Path.GetFileNameWithoutExtension(sourcePath);
    }

    private static TextBlock CreateHintText(string text)
    {
        var hint = new TextBlock
        {
            Text = text,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.FindResource("ColorBrushGray3"),
            Margin = new Thickness(5d, 8d, 5d, 8d)
        };
        return hint;
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
    }

    private static readonly string[] BedrockPackageExtensions = [".appx", ".msix", ".appxbundle", ".msixbundle", ".msixvc"];

    /// <summary>
    ///     获取目录内的基岩版安装包文件（按扩展名过滤）。
    /// </summary>
    private static List<string> GetPackageFiles(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        return Directory.GetFiles(directory)
            .Where(f => BedrockPackageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f)
            .ToList();
    }

    /// <summary>
    ///     判断 URL 末段是否为安装包文件名。FE3 解析出的地址无扩展名，不能覆盖默认文件名。
    /// </summary>
    private static bool IsPackageFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        return BedrockPackageExtensions.Contains(Path.GetExtension(fileName).ToLowerInvariant());
    }

    #endregion

    #region 在线版本下载

    private void LoadVersionList()
    {
        try
        {
            var versionListLoader = new ModLoader.LoaderTask<string, JsonObject>(
                "BedrockVersionList", ModDownload.DlBedrockListMain);
            versionListLoader.PreviewFinish += _ =>
            {
                ModBase.RunInUiWait(() => BuildVersionList(versionListLoader.output));
            };
            versionListLoader.Start();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "加载基岩版版本列表失败", ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Bedrock.List.LoadFailed"));
        }
    }

    private void BuildVersionList(JsonObject versionData)
    {
        try
        {
            _versionCache = versionData["versions"] as JsonArray;
            ApplyVersionFilter();
            RefreshUpdateHint();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "构建基岩版版本列表失败", ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Bedrock.List.BuildFailed"));
        }
    }

    /// <summary>
    ///     按搜索框关键词与 UWP/GDK 过滤器重建版本列表，并按系列分组为可折叠卡片。
    /// </summary>
    private void ApplyVersionFilter()
    {
        if (PanVersionList is null) return;

        PanVersionList.Children.Clear();
        _versionButtons.Clear();
        _versionAvailable.Clear();
        _versionBuildTypes.Clear();

        if (_versionCache is null || _versionCache.Count == 0)
        {
            LabVersionSummary.Text = Lang.Text("Bedrock.List.Empty");
            PanVersionList.Children.Add(CreateHintText(Lang.Text("Bedrock.List.EmptyHint")));
            return;
        }

        var keyword = (SearchBox.Text ?? "").Trim();

        // 数据已按版本号降序排列，这里顺序分组即可
        var grouped = new List<(string Series, List<JsonObject> Items)>();
        var total = 0;

        foreach (var node in _versionCache)
        {
            if (node is not JsonObject version) continue;

            var versionId = (string)version["id"] ?? "";
            var buildType = (string)version["buildType"] ?? "UWP";

            if (keyword.Length > 0 && !versionId.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                continue;
            if (_versionFilter == "uwp" && !buildType.Equals("UWP", StringComparison.OrdinalIgnoreCase))
                continue;
            if (_versionFilter == "gdk" && !buildType.Equals("GDK", StringComparison.OrdinalIgnoreCase))
                continue;

            var series = (string)version["series"] ?? Lang.Text("Bedrock.List.OtherSeries");
            if (grouped.Count == 0 || grouped[^1].Series != series)
                grouped.Add((series, new List<JsonObject>()));
            grouped[^1].Items.Add(version);
            total++;
        }

        LabVersionSummary.Text = keyword.Length > 0
            ? Lang.Text("Bedrock.List.Found", total)
            : Lang.Text("Bedrock.List.Total", total);

        if (total == 0)
        {
            LabVersionSummary.Text = Lang.Text("Bedrock.List.NoMatch");
            PanVersionList.Children.Add(CreateHintText(Lang.Text("Bedrock.List.NoMatchHint")));
            return;
        }

        // 搜索时展开全部结果，否则只展开最新的一组
        var expandAll = keyword.Length > 0;
        for (var i = 0; i < grouped.Count; i++)
            PanVersionList.Children.Add(BuildSeriesCard(grouped[i].Series, grouped[i].Items, expandAll || i == 0));
    }

    /// <summary>
    ///     构建一个版本系列的折叠卡片。展开状态的卡片需要手动安装内容。
    /// </summary>
    private MyCard BuildSeriesCard(string series, List<JsonObject> items, bool expand)
    {
        var content = new StackPanel
        {
            Tag = "install",
            Margin = new Thickness(15, 36, 15, 0)
        };

        void Install(StackPanel stack)
        {
            foreach (var version in items)
                stack.Children.Add(BuildVersionRow(version));
        }

        var card = new MyCard
        {
            Title = $"{series}  ({items.Count})",
            Margin = new Thickness(0, 0, 0, 8),
            SwapControl = content,
            InstallMethod = Install
        };
        card.Children.Add(content);

        if (expand)
            card.StackInstall();
        else
            card.IsSwapped = true;

        return card;
    }

    private MyListItem BuildVersionRow(JsonObject version)
    {
        var versionId = (string)version["id"] ?? Lang.Text("Bedrock.List.UnknownVersion");
        var releaseDate = (string)version["releaseDate"] ?? "";
        var buildType = (string)version["buildType"] ?? "UWP";
        var available = (bool?)version["available"] ?? true;
        var webAvailable = (bool?)version["webAvailable"] ?? available;

        _versionAvailable[versionId] = available;
        _versionBuildTypes[versionId] = buildType;

        MyIconButton? downloadBtn = null;
        if (available)
        {
            downloadBtn = new MyIconButton
            {
                SvgIcon = "lucide/download",
                Tag = versionId
            };
            downloadBtn.Click += BedrockVersionDownload_Click;
            _versionButtons[versionId] = downloadBtn;
        }

        var tags = new List<string> { buildType };
        // GDK 版为 .msixvc 便携包，解包后直接运行，可与已注册的 UWP 版本共存
        if (buildType.Equals("GDK", StringComparison.OrdinalIgnoreCase)) tags.Add(Lang.Text("Bedrock.List.GdkPortable"));

        var row = new MyListItem
        {
            Title = versionId,
            Info = releaseDate,
            Tags = tags,
            Type = available ? MyListItem.CheckType.Clickable : MyListItem.CheckType.None,
            Height = 42,
            SvgIcon = "lucide/package",
            Tag = versionId
        };

        if (available)
        {
            row.Buttons = new[] { downloadBtn! };
            row.Click += (_, _) => BedrockVersionDownload_Click(downloadBtn!, EventArgs.Empty);
        }
        else if (webAvailable)
        {
            // 应用内没有下载源，但 mcappx 站上有该版本：改为常显的「网站下载」文字入口，点击打开对应系列页
            var webBtn = new MyTextButton
            {
                Text = Lang.Text("Bedrock.Version.WebDownload"),
                FontSize = 12,
                Height = 18,
                Padding = new Thickness(2, 0, 2, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 0),
                ToolTip = Lang.Text("Bedrock.Version.WebDownloadTip"),
                Tag = versionId
            };
            webBtn.Click += BedrockVersionWebDownload_Click;
            MyListItem.SetColumnSpan(webBtn, 10);
            MyListItem.SetRowSpan(webBtn, 10);
            row.MinPaddingRight = 78;
            row.Children.Add(webBtn);
        }
        else
        {
            // 应用内没有下载源，mcappx 站上也没有这个版本：只标注无下载途径，不提供任何入口
            var noWayText = new TextBlock
            {
                Text = Lang.Text("Bedrock.List.NoSource"),
                FontSize = 12,
                Foreground = (Brush)FindResource("ColorBrushGray3"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 0),
                IsHitTestVisible = false
            };
            MyListItem.SetColumnSpan(noWayText, 10);
            MyListItem.SetRowSpan(noWayText, 10);
            row.MinPaddingRight = 78;
            row.Children.Add(noWayText);
        }

        UpdateVersionButtonState(versionId);
        return row;
    }

    private void BedrockVersionWebDownload_Click(object sender, EventArgs e)
    {
        if (sender is not MyTextButton btn || btn.Tag is not string versionId) return;

        var pageUrl = GetMcAppxPageUrl(versionId);
        ModBase.OpenWebsite(pageUrl);
        LabDetail.Text = Lang.Text("Bedrock.Version.PageOpened", versionId);
    }

    /// <summary>
    ///     刷新单个版本行右侧按钮的图标、可用性与提示。
    /// </summary>
    private void UpdateVersionButtonState(string versionId)
    {
        if (!_versionButtons.TryGetValue(versionId, out var btn)) return;

        var buildType = _versionBuildTypes.TryGetValue(versionId, out var type) ? type : "UWP";
        var isGdk = buildType.Equals("GDK", StringComparison.OrdinalIgnoreCase);

        if (_downloadingVersions.Contains(versionId))
        {
            btn.SvgIcon = "lucide/refresh-cw";
            btn.IsEnabled = false;
            btn.ToolTip = Lang.Text("Bedrock.Version.Downloading");
        }
        else if (_installingVersions.Contains(versionId))
        {
            btn.SvgIcon = "lucide/refresh-cw";
            btn.IsEnabled = false;
            btn.ToolTip = Lang.Text("Bedrock.Local.Installing");
        }
        else if (_localVersionIds.Contains(versionId))
        {
            btn.SvgIcon = "lucide/circle-check";
            btn.IsEnabled = false;
            btn.ToolTip = isGdk
                ? Lang.Text("Bedrock.Version.DownloadedGdk")
                : Lang.Text("Bedrock.Version.Downloaded");
        }
        else
        {
            btn.SvgIcon = "lucide/download";
            btn.IsEnabled = true;
            btn.ToolTip = Lang.Text("Bedrock.Version.DownloadTooltip");
        }
    }

    private void RefreshVersionRowStates()
    {
        foreach (var versionId in _versionButtons.Keys.ToList())
            UpdateVersionButtonState(versionId);
    }

    /// <summary>
    ///     生成 mcappx 上对应版本的页面地址。
    ///     mcappx 的路径是「基岩版 / 系列」，而不是完整版本号：直接拼完整版本号会打开 404 页面。
    ///     26.x 起版本号第二段是补丁号，系列按十位归并（26.45 属于 26.40）；
    ///     更早的版本第二段本身就是系列（0.12.0 属于 0.12，1.21.120.21 属于 1.21）。
    /// </summary>
    private static string GetMcAppxPageUrl(string versionId)
    {
        var parts = versionId.Split('.');
        if (parts.Length >= 2 && int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor))
        {
            var seriesMinor = major >= 20 ? minor / 10 * 10 : minor;
            return $"https://www.mcappx.com/bedrock/{major}.{seriesMinor}/";
        }
        return "https://www.mcappx.com/bedrock/";
    }

    private async void BedrockVersionDownload_Click(object sender, EventArgs e)
    {
        if (sender is not MyIconButton btn || btn.Tag is not string versionId)
            return;

        // 没有 Appx 下载源的版本不提供任何下载入口
        if (_versionAvailable.TryGetValue(versionId, out var available) && !available)
            return;

        if (_downloadingVersions.Contains(versionId))
            return;

        var buildType = ModDownload.GetBedrockBuildType(versionId);

        _downloadingVersions.Add(versionId);
        UpdateVersionButtonState(versionId);

        try
        {
            var downloadInfo = await ModDownload.GetBedrockDownloadUrlsAsync(versionId);
            if (downloadInfo is not null)
            {
                var (urls, md5, resolvedBuildType) = downloadInfo.Value;
                if (urls.Count > 0)
                {
                    StartBedrockDownload(urls, md5, versionId, resolvedBuildType);
                    return;
                }
            }

            _downloadingVersions.Remove(versionId);
            UpdateVersionButtonState(versionId);

            var webUrl = GetMcAppxPageUrl(versionId);
            ModBase.OpenWebsite(webUrl);
            LabDetail.Text = Lang.Text("Bedrock.Version.PageOpened", versionId);
            ModBase.Log(
                $"[Bedrock] 无法解析 {versionId} 的下载地址（{buildType}），打开网页: {webUrl}",
                ModBase.LogLevel.Normal,
                userSummary: Lang.Text("Bedrock.Download.OpeningPage", versionId));
        }
        catch (Exception ex)
        {
            _downloadingVersions.Remove(versionId);
            UpdateVersionButtonState(versionId);
            ModBase.Log(ex, "解析基岩版下载地址失败", ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Bedrock.Download.ResolveFailedSummary", versionId, ex.Message));
        }
    }

    private void StartBedrockDownload(List<string> urls, string? md5, string versionId, string buildType)
    {
        try
        {
            var saveDir = ModBedrockUwp.GetVersionDirectory(BedrockVersionsDir, versionId);
            Directory.CreateDirectory(saveDir);

            // GDK 版是 .msixvc，UWP 版是 .appx
            var extension = buildType.Equals("GDK", StringComparison.OrdinalIgnoreCase) ? ".msixvc" : ".appx";
            var fileName = "Minecraft_Bedrock_" + versionId + extension;

            // FE3 解析出的地址不带扩展名，此时保留默认文件名
            try
            {
                var uri = new Uri(urls[0]);
                var seg = uri.Segments[^1].TrimEnd('/');
                if (IsPackageFileName(seg))
                    fileName = seg;
            }
            catch { }

            var savePath = Path.Combine(saveDir, fileName);

            var downloadFile = BedrockDownload.CreatePackage(urls, savePath, md5);

            var loaderName = Lang.Text("Bedrock.Download.Title") + " " + versionId;
            var downloadLoader = new LoaderDownload(
                loaderName,
                new List<DownloadFile> { downloadFile }
            );

            var combo = new ModLoader.LoaderCombo<string>(
                loaderName,
                new List<ModLoader.LoaderBase> { downloadLoader }
            );

            _downloadingVersions.Add(versionId);
            UpdateVersionButtonState(versionId);

            // 下载完成后刷新本地版本列表
            combo.OnStateChangedUi += (_, newState, _) =>
            {
                if (newState is ModBase.LoadState.Finished)
                {
                    _downloadingVersions.Remove(versionId);
                    ModBase.RunInUi(() =>
                    {
                        RefreshLocalVersions();
                        LabStatus.Text = Lang.Text("Bedrock.Version.DownloadComplete");
                        LabDetail.Text = buildType.Equals("GDK", StringComparison.OrdinalIgnoreCase)
                            ? Lang.Text("Bedrock.Version.DownloadSavedGdk", versionId)
                            : Lang.Text("Bedrock.Version.DownloadSaved", versionId);
                    });
                }
                else if (newState is ModBase.LoadState.Failed or ModBase.LoadState.Aborted)
                {
                    _downloadingVersions.Remove(versionId);
                    ModBase.RunInUi(() => UpdateVersionButtonState(versionId));
                }
            };

            ModLoader.LoaderTaskbarAdd(combo);
            combo.Start();

            ModBase.Log(
                $"[Bedrock] 下载任务已添加: {versionId} ({urls.Count} 个 CDN 源)",
                ModBase.LogLevel.Normal,
                userSummary: Lang.Text("Bedrock.Download.Started", versionId, urls.Count));
        }
        catch (Exception ex)
        {
            _downloadingVersions.Remove(versionId);
            UpdateVersionButtonState(versionId);
            ModBase.Log(ex, "基岩版下载失败", ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Bedrock.Download.FailedSummary", ex.Message));
        }
    }

    #endregion

    #region 安装

    private void InstallBedrockPackage(string filePath, string versionId, bool migrateStore = false)
    {
        Task.Run(async () =>
        {
            string? dataBackup = null;
            var dependencyTimeout = false;
            async Task InstallAsync()
            {
                ModBase.Log($"[Bedrock] 开始安装: {filePath}", ModBase.LogLevel.Normal);

                ModBase.RunInUi(() =>
                {
                    LabStatus.Text = Lang.Text("Bedrock.Install.CheckingEnvironment");
                    LabDetail.Text = Lang.Text("Bedrock.Install.CheckingDependencies");
                });

                // 结束正在运行的基岩版，避免文件被占用
                ModBedrockUwp.StopMinecraftProcesses();

                // 参考 BedrockBoot：安装前补齐安装包 Manifest 声明的 VCLibs / .NET Native 等 UWP 依赖
                await ModBedrockUwp.EnsureDependenciesAsync(filePath).ConfigureAwait(false);

                ModBase.RunInUi(() =>
                {
                    LabStatus.Text = Lang.Text("Bedrock.Install.Installing");
                    LabDetail.Text = Lang.Text("Bedrock.Install.InstallingVersion", versionId);
                });

                // 商店版是「已打包」版本，未打包的旧版本无法覆盖注册（0x80073CFB）。
                // 先备份应用数据再完整卸载，安装完成后恢复；开发者注册版则可以直接覆盖注册。
                if (migrateStore)
                {
                    ModBase.Log("[Bedrock] 检测到商店版基岩版，先备份应用数据并完整卸载", ModBase.LogLevel.Normal);
                    ModBase.RunInUi(() =>
                    {
                        LabStatus.Text = Lang.Text("Bedrock.Install.SavingData");
                        LabDetail.Text = Lang.Text("Bedrock.Install.SavingDataDetail");
                    });
                    dataBackup = ModBedrockUwp.BackupPackageData(versionId,
                        text => ModBase.RunInUi(() => LabDetail.Text = text));
                    ModBase.RunInUi(() =>
                    {
                        LabStatus.Text = Lang.Text("Bedrock.Install.Replacing");
                        LabDetail.Text = Lang.Text("Bedrock.Install.PreservingData");
                    });
                    ModBedrockUwp.UninstallCompletely();
                }

                BedrockAppxDeployment.InstallWithFallback(
                    () => InstallWithRegister(filePath, versionId),
                    () => !migrateStore && ModBedrockUwp.GetInstalledPackage() is not null,
                    firstEx =>
                    {
                        ModBase.Log($"[Bedrock] 覆盖注册失败，改为保留存档卸载后重试: {firstEx.Message}",
                            ModBase.LogLevel.Normal);
                        ModBase.RunInUi(() =>
                        {
                            LabStatus.Text = Lang.Text("Bedrock.Install.Replacing");
                            LabDetail.Text = Lang.Text("Bedrock.Install.PreservingData");
                        });
                        ModBedrockUwp.UninstallPreservingData();
                    }, dataBackup, () =>
                    {
                        ModBase.Log($"[Bedrock] 正在恢复商店版数据: {dataBackup}", ModBase.LogLevel.Normal);
                        ModBase.RunInUi(() =>
                        {
                            LabStatus.Text = Lang.Text("Bedrock.Install.RestoringData");
                            LabDetail.Text = Lang.Text("Bedrock.Install.RestoringDataDetail");
                        });
                    });

                ModBase.Log($"[Bedrock] 安装完成: {versionId}",
                    ModBase.LogLevel.Normal,
                    userSummary: Lang.Text("Bedrock.Install.SuccessSummary", versionId));

                ModBase.RunInUi(() =>
                {
                    LabStatus.Text = Lang.Text("Bedrock.Install.Success");
                    LabDetail.Text = Lang.Text("Bedrock.Install.InstalledVersion", versionId);
                    BtnLaunch.Text = Lang.Text("Bedrock.Action.Launch");
                });
            }

            try
            {
                await BedrockAppxDeployment.ExecuteInstallAsync(ShowDelayedDeployment, InstallAsync);
            }
            catch (Exception ex) when (ex is BedrockAppxDeployment.InstallCancelledException)
            {
                ModBase.Log($"[Bedrock] 安装未继续：{ex.Message}", ModBase.LogLevel.Normal);
                ModBase.RunInUi(() =>
                {
                    LabStatus.Text = Lang.Text("Bedrock.Install.Cancelled");
                    LabDetail.Text = ex.Message;
                });
            }
            catch (Exception ex)
            {
                dependencyTimeout = ex is BedrockAppxDeployment.DeploymentTimeoutException { IsDependency: true };
                var summary = Lang.Text("Bedrock.Install.FailedSummary", versionId, ex.Message);
                if (dataBackup is not null)
                {
                    summary += Environment.NewLine + $"商店版数据已备份到：{dataBackup}";
                    ModBase.Log($"[Bedrock] 商店版数据备份保留在 {dataBackup}，修复后可在该目录手动恢复存档",
                        ModBase.LogLevel.Normal);
                }

                ModBase.Log(ex, "基岩版安装失败", ModBase.LogLevel.Feedback, userSummary: summary);

                ModBase.RunInUi(() =>
                {
                    var timedOut = ex is BedrockAppxDeployment.DeploymentTimeoutException;
                    if (timedOut && !dependencyTimeout) InvalidateRegistration();
                    LabStatus.Text = Lang.Text("Bedrock.Install.Failed");
                    LabDetail.Text = timedOut ? ex.Message : Lang.Text("Bedrock.Install.FailedHint", filePath);
                });
            }
            finally
            {
                ModBase.RunInUi(() =>
                {
                    _installingVersions.Remove(versionId);
                    RefreshLaunchAvailability();
                    RefreshLocalVersions();
                    if (!dependencyTimeout) DetectBedrockInstallation();
                });
            }
        });
    }

    /// <summary>
    ///     参考 BedrockBoot：使用开发模式注册安装基岩版包。
    ///     开发模式（Add-AppxPackage -Register）安装的包不会被 Microsoft Store 自动更新。
    ///     对所有 UWP 格式（.appx / .msix / .appxbundle / .msixbundle）统一处理：解压 → 删除签名 → 注册。
    ///     GDK 的 .msixvc 走 <see cref="InstallGdkPackage" />，不会进入这里。
    /// </summary>
    /// <param name="filePath">安装包文件路径</param>
    /// <param name="versionId">版本标识</param>
    private void InstallWithRegister(string filePath, string versionId)
    {
        var extractDir = ModBedrockUwp.GetVersionDirectory(Path.Combine(BedrockVersionsDir, "extracted"), versionId);

        ModBase.Log($"[Bedrock] 解压安装包到: {extractDir}", ModBase.LogLevel.Normal);

        // 清理旧解压目录
        if (Directory.Exists(extractDir))
            Directory.Delete(extractDir, true);
        Directory.CreateDirectory(extractDir);

        // 解压安装包（.appx / .msix / .appxbundle 本质都是 ZIP 格式）
        ExtractPackageOrThrow(filePath, extractDir);

        // 验证 AppxManifest.xml 存在；.appxbundle / .msixbundle 解压后只有内部包，需要再解一层
        var manifestPath = Path.Combine(extractDir, "AppxManifest.xml");
        if (!File.Exists(manifestPath))
        {
            var innerPackage = Directory.GetFiles(extractDir, "*.appx")
                .Concat(Directory.GetFiles(extractDir, "*.msix"))
                .OrderByDescending(f => Path.GetFileName(f).Contains("x64", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();

            if (innerPackage is null)
                throw new BedrockAppxDeployment.DeploymentFailedException(
                    Lang.Text("Bedrock.Install.PackageUnreadable"), retryable: false);

            var innerDir = Path.Combine(extractDir, "inner");
            if (Directory.Exists(innerDir)) Directory.Delete(innerDir, true);
            Directory.CreateDirectory(innerDir);
            ExtractPackageOrThrow(innerPackage, innerDir);

            manifestPath = Path.Combine(innerDir, "AppxManifest.xml");
            if (!File.Exists(manifestPath))
                throw new BedrockAppxDeployment.DeploymentFailedException(
                    Lang.Text("Bedrock.Install.PackageUnreadable"), retryable: false);

            extractDir = innerDir;
            ModBase.Log($"[Bedrock] 已从包束中取出内部安装包: {Path.GetFileName(innerPackage)}",
                ModBase.LogLevel.Normal);
        }

        // 参考 BedrockBoot：删除签名文件，阻止 Microsoft Store 更新
        var sigPath = Path.Combine(extractDir, "AppxSignature.p7x");
        if (File.Exists(sigPath))
        {
            File.Delete(sigPath);
            ModBase.Log("[Bedrock] 已删除 AppxSignature.p7x，阻止 Store 自动更新", ModBase.LogLevel.Normal);
        }
        var blockMapPath = Path.Combine(extractDir, "AppxBlockMap.xml");
        if (File.Exists(blockMapPath)) File.Delete(blockMapPath);

        // 参考 BedrockLauncher.Core：改写 Manifest（提升版本号、TrustLevel、runFullTrust、SCCD、Extensions）
        ModBedrockUwp.EditManifest(extractDir, $"Minecraft {versionId}");
        ModBase.Log("[Bedrock] 已改写 AppxManifest.xml 以支持旧版本安装", ModBase.LogLevel.Normal);

        // 补齐 Manifest 声明的 VCLibs 等依赖，缺失时安装会报 0x80073CF3
        ModBedrockUwp.EnsureDependenciesAsync(filePath).GetAwaiter().GetResult();

        // 补全 .msixvc 增量更新包可能缺失的资源文件
        var splashPath = Path.Combine(extractDir, "MCSplashScreen.png");
        if (!File.Exists(splashPath))
        {
            ModBase.Log("[Bedrock] 补全缺失的 MCSplashScreen.png", ModBase.LogLevel.Normal);
            CreateMinimalPng(splashPath);
        }

        // 检查开发者模式：-Register 需要开发者模式（或组策略放行）
        var devMode = PCL.Core.Utils.OS.WindowsDeveloperMode.Read();
        if (devMode is not (PCL.Core.Utils.OS.DeveloperModeStatus.Enabled or PCL.Core.Utils.OS.DeveloperModeStatus.Managed))
        {
            ModBase.Log("[Bedrock] 开发者模式未启用，尝试自动启用...", ModBase.LogLevel.Normal);
            EnableDeveloperMode();
            devMode = PCL.Core.Utils.OS.WindowsDeveloperMode.Read();
        }

        if (devMode == PCL.Core.Utils.OS.DeveloperModeStatus.Enabled)
        {
            var registerResult = BedrockAppxDeployment.Register(manifestPath);
            if (registerResult.Succeeded)
            {
                ModBase.Log("[Bedrock] 开发者模式注册成功，Store 不会自动更新此版本", ModBase.LogLevel.Normal);
                return;
            }

            ModBase.Log($"[Bedrock] -Register 失败，尝试重新打包为 .appx：{registerResult.Error}",
                ModBase.LogLevel.Normal);
        }
        else if (devMode == PCL.Core.Utils.OS.DeveloperModeStatus.Managed)
        {
            throw new BedrockAppxDeployment.DeploymentFailedException(
                Lang.Text("Bedrock.Install.DeveloperModeManaged"), retryable: false);
        }
        else
        {
            // 无法自动启用时给出明确引导，而不是悄悄回退到注定失败的重打包安装
            var statusKey = devMode switch
            {
                PCL.Core.Utils.OS.DeveloperModeStatus.SideloadOnly => "Bedrock.DeveloperMode.SideloadOnly",
                PCL.Core.Utils.OS.DeveloperModeStatus.Disabled => "Bedrock.DeveloperMode.Disabled",
                _ => "Bedrock.DeveloperMode.Unknown"
            };
            var choice = ModBase.RunInUiWait(() => ModMain.MyMsgBox(
                Lang.Text("Bedrock.Install.DeveloperModeGuide", Lang.Text(statusKey)),
                Lang.Text("Bedrock.DeveloperMode.Title"),
                Lang.Text("Bedrock.DeveloperMode.Open"),
                Lang.Text("Bedrock.Install.ContinueDirect"),
                Lang.Text("Common.Action.Cancel")));
            if (choice == 1)
            {
                try
                {
                    PCL.Core.Utils.OS.WindowsDeveloperMode.OpenSettings();
                }
                catch (Exception ex)
                {
                    ModBase.Log(ex, "无法打开 Windows 开发者设置", ModBase.LogLevel.Hint,
                        userSummary: Lang.Text("Bedrock.DeveloperMode.OpenFailed"));
                }
                throw new BedrockAppxDeployment.InstallCancelledException(
                    Lang.Text("Bedrock.Install.DeveloperModeRequired"));
            }
            if (choice != 2)
                throw new BedrockAppxDeployment.InstallCancelledException(Lang.Text("Bedrock.Install.Cancelled"));
            ModBase.Log("[Bedrock] 用户选择继续直接安装（未启用开发者模式）", ModBase.LogLevel.Normal);
        }

        // 方式2：重新打包为 .appx 后安装（回退方案）
        var appxPath = Path.Combine(Path.GetDirectoryName(filePath)!, $"Minecraft_Bedrock_{versionId}.appx");
        if (File.Exists(appxPath)) File.Delete(appxPath);
        ZipFile.CreateFromDirectory(extractDir, appxPath);

        BedrockAppxDeployment.Install(appxPath);
    }

    private static void ExtractPackageOrThrow(string packagePath, string targetDirectory)
    {
        try
        {
            ZipFile.ExtractToDirectory(packagePath, targetDirectory);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            ModBase.Log($"[Bedrock] 解压安装包失败：{ex.Message}", ModBase.LogLevel.Normal);
            throw new BedrockAppxDeployment.DeploymentFailedException(
                Lang.Text("Bedrock.Install.PackageUnreadable"), retryable: false);
        }
    }

    #region 开发者模式检测（参考 BedrockBoot DeveloperModeHelper）

    /// <summary>
    ///     参考 BedrockBoot DeveloperModeHelper.IsDeveloperModeViaPowerShell：
    ///     检查注册表确认开发者模式或旁加载模式是否已启用。
    ///     开发者模式（AllowDevelopmentWithoutDevLicense = 1）或
    ///     旁加载模式（AllowAllTrustedApps = 1）均可支持 Add-AppxPackage -Register。
    /// </summary>
    private static bool IsDeveloperModeEnabled()
    {
        try
        {
            var result = ModBase.ShellAndGetOutput("powershell.exe",
                "-NoProfile -Command \"" +
                "$paths = @('HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\AppModelUnlock', " +
                "'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\Appx'); " +
                "foreach ($p in $paths) { " +
                "  try { $v = Get-ItemProperty -Path $p -Name 'AllowDevelopmentWithoutDevLicense' -ErrorAction Stop; " +
                "    if ($v.AllowDevelopmentWithoutDevLicense -eq 1) { Write-Output 'true'; exit } " +
                "  } catch { } " +
                "}; " +
                "try { $v = Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\AppModelUnlock' -Name 'AllowAllTrustedApps' -ErrorAction Stop; " +
                "  if ($v.AllowAllTrustedApps -eq 1) { Write-Output 'true'; exit } " +
                "} catch { }; " +
                "Write-Output 'false'\"",
                timeout: 10000);

            return result.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 开发者模式检测失败: {ex.Message}", ModBase.LogLevel.Normal);
            return false;
        }
    }

    /// <summary>
    ///     尝试启用开发者模式（需要管理员权限）。
    ///     参考 BedrockBoot CoreOptions.IsAutoOpenDevelopment。
    /// </summary>
    private static bool EnableDeveloperMode()
    {
        try
        {
            var result = ModBase.ShellAndGetOutput("powershell.exe",
                "-NoProfile -Command \"" +
                "try { " +
                "  New-Item -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\AppModelUnlock' -Force -ErrorAction SilentlyContinue | Out-Null; " +
                "  Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\AppModelUnlock' -Name 'AllowDevelopmentWithoutDevLicense' -Value 1 -ErrorAction Stop; " +
                "  Write-Output 'true' " +
                "} catch { Write-Output 'false' }\"",
                timeout: 10000);

            return result.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 启用开发者模式失败: {ex.Message}", ModBase.LogLevel.Normal);
            return false;
        }
    }

    #endregion

    /// <summary>
    ///     创建一个最小的 1x1 白色 PNG 文件，用于补全 .msixvc 增量更新包缺失的启动画面。
    /// </summary>
    private static void CreateMinimalPng(string path)
    {
        // 有效的 1x1 白色 PNG（base64），使用 System.Drawing 生成
        try
        {
            // 尝试通过 PowerShell 生成（利用系统自带的 GDI+）
            var psScript = $@"
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap(1, 1)
$bmp.SetPixel(0, 0, [System.Drawing.Color]::White)
$bmp.Save('{path.Replace("'", "''")}', [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
";
            ModBase.ShellAndGetOutput("powershell.exe",
                $"-NoProfile -Command \"{psScript}\"",
                timeout: 10000);
        }
        catch
        {
            // 回退：写入硬编码的最小 PNG
            var png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP4z8BQDwAFeAFK5RqavAAAAABJRU5ErkJggg==");
            File.WriteAllBytes(path, png);
        }
    }

    #endregion
}
