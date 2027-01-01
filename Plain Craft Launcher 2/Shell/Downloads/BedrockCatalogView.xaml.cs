using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FluentValidation;
using PCL.Core.App.Localization;
using PCL.Network;
using PCL.Network.Loaders;

namespace PCL;

/// <summary>
///     下载页的 Bedrock 分类，排版对齐 Java 组的下载页：
///     顶部「最新版本」卡片（最新正式版 + 最新预览版），下面按通道分组的可折叠卡片。
/// </summary>
public partial class BedrockCatalogView
{
    private static readonly (string Channel, string TitleKey)[] Sections =
    [
        ("release", "Download.Bedrock.Channel.Release"),
        ("preview", "Download.Bedrock.Channel.Preview"),
        ("beta", "Download.Bedrock.Channel.Beta")
    ];

    private readonly HashSet<string> _downloading = new(StringComparer.OrdinalIgnoreCase);
    private JsonArray? _versions;
    private bool _hooked;
    private string? _selectedVersion;
    private readonly Dictionary<string, bool?> _leviSupport = new(StringComparer.OrdinalIgnoreCase);

    public BedrockCatalogView()
    {
        InitializeComponent();
        TextInstanceName.ValidateRules = [new InstanceNameValidator()];
        Loaded += (_, _) => Init();
        BtnSelectBack.Click += (_, _) => ExitSelectPage();
        BtnStartDownload.Click += (_, _) => StartSelectedDownload();
    }

    /// <summary>版本名称只作为显示名写入元数据，留空时回退到版本号，因此只校验长度与控制字符。</summary>
    private sealed class InstanceNameValidator : AbstractValidator<string>
    {
        public InstanceNameValidator()
        {
            RuleFor(x => x)
                .Must(x => x.Trim().Length <= 32 && !x.Any(char.IsControl))
                .WithMessage(_ => Lang.Text("Download.Bedrock.InstanceNameInvalid"));
        }
    }

    private void Init()
    {
        if (!_hooked)
        {
            _hooked = true;
            ModDownload.dlBedrockChannelListLoader.PreviewFinish += _ =>
                ModBase.RunInUiWait(() => Apply(ModDownload.dlBedrockChannelListLoader.output));
            ModDownload.dlBedrockChannelListLoader.OnStateChangedUi += (_, state, _) =>
            {
                if (state is ModBase.LoadState.Finished)
                    ModBase.RunInUi(() => Apply(ModDownload.dlBedrockChannelListLoader.output));
                else if (state is ModBase.LoadState.Failed or ModBase.LoadState.Aborted)
                    ModBase.RunInUi(() => ShowHint(Lang.Text("Download.Bedrock.LoadFailed"), true));
            };
        }

        if (ModDownload.dlBedrockChannelListLoader.output is not null)
        {
            Apply(ModDownload.dlBedrockChannelListLoader.output);
            return;
        }

        PanLoad.Visibility = Visibility.Visible;
        ModDownload.dlBedrockChannelListLoader.Start();
    }

    private void Apply(JsonObject? data)
    {
        PanLoad.Visibility = Visibility.Collapsed;
        _versions = data?["versions"] as JsonArray;
        PanMain.Children.Clear();

        if (_versions is null || _versions.Count == 0)
        {
            ShowHint(Lang.Text("Download.Bedrock.Empty"), true);
            return;
        }

        var all = _versions.OfType<JsonObject>().ToList();
        PanMain.Children.Add(BuildLatestCard(all));
        foreach (var (channel, titleKey) in Sections)
        {
            var items = all.Where(v => ((string?)v["channel"] ?? "release") == channel).ToList();
            if (items.Count == 0) continue;
            PanMain.Children.Add(BuildSection(Lang.Text(titleKey), items));
        }
    }

    /// <summary>顶部「最新版本」卡片：沿用 Java 下载页的 WorkspaceCard + StackInstall 写法。</summary>
    private FrameworkElement BuildLatestCard(List<JsonObject> all)
    {
        var card = new WorkspaceCard { Title = Lang.Text("Download.Bedrock.LatestTitle"), Margin = new Thickness(0d, 0d, 0d, 15d) };
        var latest = new List<JsonObject>();
        var release = all.FirstOrDefault(v => ((string?)v["channel"] ?? "") == "release");
        if (release is not null)
        {
            var item = (JsonObject)release.DeepClone();
            item["lore"] = Lang.Text("Download.Bedrock.Latest.Release") + "，" +
                           Lang.Text("Download.Bedrock.PublishedAt", (string?)release["releaseDate"] ?? "");
            latest.Add(item);
        }

        var preview = all.FirstOrDefault(v => ((string?)v["channel"] ?? "") == "preview");
        if (preview is not null)
        {
            var item = (JsonObject)preview.DeepClone();
            item["lore"] = Lang.Text("Download.Bedrock.Latest.Preview") + "，" +
                           Lang.Text("Download.Bedrock.PublishedAt", (string?)preview["releaseDate"] ?? "");
            latest.Add(item);
        }

        var panInfo = new StackPanel
        {
            Margin = new Thickness(20d, WorkspaceCard.SwapedHeight, 18d, 0d), VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = new TranslateTransform(0d, 0d), Tag = latest
        };

        void PutMethod(StackPanel stack)
        {
            foreach (var item in (IEnumerable)stack.Tag)
                stack.Children.Add(BuildRow((JsonObject)item));
        }

        WorkspaceCard.StackInstall(ref panInfo, PutMethod);
        card.Children.Add(panInfo);
        return card;
    }

    /// <summary>按通道分组的折叠卡片，折叠机制与 Java 下载页一致（SwapControl + IsSwapped）。</summary>
    private FrameworkElement BuildSection(string title, List<JsonObject> items)
    {
        var card = new WorkspaceCard { Title = $"{title} ({items.Count})", Margin = new Thickness(0d, 0d, 0d, 15d) };
        var stack = new StackPanel
        {
            Margin = new Thickness(20d, WorkspaceCard.SwapedHeight, 18d, 0d), VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = new TranslateTransform(0d, 0d), Tag = items
        };

        void PutMethod(StackPanel target)
        {
            foreach (var item in (IEnumerable)target.Tag)
                target.Children.Add(BuildRow((JsonObject)item));
        }

        card.Children.Add(stack);
        card.SwapControl = stack;
        card.InstallMethod = PutMethod;
        card.IsSwapped = true;
        return card;
    }
    private FrameworkElement BuildRow(JsonObject version)
    {
        var id = (string?)version["id"] ?? "";
        var channel = (string?)version["channel"] ?? "release";
        var buildType = (string?)version["buildType"] ?? "UWP";
        var date = (string?)version["releaseDate"] ?? "";
        var lore = (string?)version["lore"];

        // 与 Java 下载页一致：正式版草方块、预览版命令方块、Beta 金块
        var logo = channel switch
        {
            "preview" => ModBase.pathImage + "Blocks/CommandBlock.png",
            "beta" => ModBase.pathImage + "Blocks/GoldBlock.png",
            _ => ModBase.pathImage + "Blocks/Grass.png"
        };

        var info = lore is not null
            ? lore
            : (buildType + (date.Length > 0 ? " | " + date : ""));

        var item = new SelectionRow
        {
            Logo = logo,
            SnapsToDevicePixels = true,
            Title = id,
            Info = info,
            Height = 42d,
            Type = SelectionRow.CheckType.Clickable,
            Tag = id
        };
        item.Click += (_, _) => EnterSelectPage(id, buildType);
        return item;
    }

    /// <summary>像 Java 版下载页一样，先进入选择页确定加载器再开始下载。</summary>
    private void EnterSelectPage(string versionId, string buildType)
    {
        _selectedVersion = versionId;
        LabSelectTitle.Text = versionId;
        // 已有自定义显示名时回填，避免重复下载把之前的命名覆盖掉
        var existingName = ModBedrockInstance.GetDisplayName(ModBedrockInstance.VersionsDirectory, versionId);
        TextInstanceName.Text = existingName == versionId ? "" : existingName;
        CheckLeviLamina.Checked = ModBedrockLoader.GetLoader(versionId) == ModBedrockLoader.LeviLamina;
        PanBack.Visibility = Visibility.Collapsed;
        PanSelect.Visibility = Visibility.Visible;
        BtnStartDownload.Show = true;
        RefreshLeviSupport(versionId, buildType);
    }

    private void ExitSelectPage()
    {
        _selectedVersion = null;
        BtnStartDownload.Show = false;
        PanSelect.Visibility = Visibility.Collapsed;
        PanBack.Visibility = Visibility.Visible;
    }

    /// <summary>后台查询该版本是否有 LeviLamina 适配构建；没有时置灰选项（对齐 Java 版的 GetError 处理）。</summary>
    private async void RefreshLeviSupport(string versionId, string buildType)
    {
        if (_leviSupport.TryGetValue(versionId, out var cached))
        {
            ApplyLeviSupport(versionId, cached);
            return;
        }

        // LeviLamina 客户端只发布 GDK 构建的适配，UWP 包没有可注入的游戏主程序
        if (!buildType.Equals("GDK", StringComparison.OrdinalIgnoreCase))
        {
            _leviSupport[versionId] = false;
            ApplyLeviSupport(versionId, false);
            return;
        }

        try
        {
            var supported = await Task.Run(() => ModBedrockLeviLamina.IsVersionSupported(versionId));
            _leviSupport[versionId] = supported;
            ApplyLeviSupport(versionId, supported);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[Download] 检查 LeviLamina 适配失败：{versionId}", ModBase.LogLevel.Debug);
        }
    }

    private void ApplyLeviSupport(string versionId, bool? supported)
    {
        if (_selectedVersion != versionId) return;
        var unavailable = supported == false;
        CheckLeviLamina.IsEnabled = !unavailable;
        if (unavailable) CheckLeviLamina.Checked = false;
        LabLeviUnavailable.Visibility = unavailable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartSelectedDownload()
    {
        if (_selectedVersion is not { } versionId) return;
        TextInstanceName.Validate();
        if (!TextInstanceName.IsValidated) return;
        var targetId = ResolveTargetId(versionId, TextInstanceName.Text.Trim(), out var displayName);
        // 适配检查还没出结果时放行，由安装阶段的兜底提示接管
        var wantLevi = CheckLeviLamina.Checked == true &&
                       (!_leviSupport.TryGetValue(versionId, out var supported) || supported != false);
        ModBedrockLoader.SetLoader(targetId, wantLevi ? ModBedrockLoader.LeviLamina : ModBedrockLoader.Vanilla);
        ExitSelectPage();
        StartDownload(versionId, targetId, wantLevi, displayName);
    }

    /// <summary>
    ///     决定本次安装写入哪个版本标识：同版本已有实例且换了个名字时，另起一个新标识安装第二份实例，
    ///     否则复用原标识（重复下载即更新原实例）。
    /// </summary>
    private string ResolveTargetId(string versionId, string instanceName, out string displayName)
    {
        var versionsDirectory = ModBedrockInstance.VersionsDirectory;
        var existingName = ModBedrockInstance.GetDisplayName(versionsDirectory, versionId);
        if (IsVersionOccupied(versionId) && instanceName.Length > 0 &&
            !instanceName.Equals(existingName, StringComparison.Ordinal))
        {
            displayName = instanceName;
            return CreateDuplicateId(versionId);
        }

        displayName = instanceName.Length > 0 ? instanceName : versionId;
        return versionId;
    }

    /// <summary>版本标识是否已被实例、安装包或进行中的下载任务占用。</summary>
    private bool IsVersionOccupied(string versionId)
    {
        if (_downloading.Contains(versionId)) return true;
        try
        {
            var versionsDirectory = ModBedrockInstance.VersionsDirectory;
            if (BedrockLibraryScanner.Find(versionsDirectory, versionId) is not null) return true;
            // 只下了一半的包扫描不到，但目录已存在，同样不能当新实例覆盖
            var packageDir = ModBedrockUwp.GetVersionDirectory(versionsDirectory, versionId);
            return Directory.Exists(packageDir) && Directory.EnumerateFileSystemEntries(packageDir).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ModBase.Log(ex, $"[Download] 检查基岩版实例占用失败：{versionId}", ModBase.LogLevel.Debug);
            return false;
        }
    }

    /// <summary>为同版本的第二个实例生成不冲突的版本标识，同时避开尚未落盘的并发下载。</summary>
    private string CreateDuplicateId(string versionId)
    {
        var versionsDirectory = ModBedrockInstance.VersionsDirectory;
        var baseName = $"{versionId} 副本";
        var candidate = baseName;
        var index = 2;
        while (_downloading.Contains(candidate) ||
               Directory.Exists(Path.Combine(versionsDirectory, candidate)) ||
               Directory.Exists(Path.Combine(versionsDirectory, "extracted", candidate)))
            candidate = $"{baseName} {index++}";
        return candidate;
    }
    private void ShowHint(string text, bool isError = false)
    {
        PanLoad.Visibility = Visibility.Collapsed;
        PanMain.Children.Clear();
        PanMain.Children.Add(new TextBlock
        {
            Text = text,
            Margin = new Thickness(4, 8, 4, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(isError ? Color.FromRgb(0xD9, 0x53, 0x4F) : Color.FromRgb(0x8A, 0x8A, 0x8A))
        });
    }

    /// <summary>
    ///     下载指定版本；GDK 构建在下载完成后立即解包安装，勾选 LeviLamina 时一并安装加载器。
    ///     UWP 包仍走「启动 → 基岩版」的注册安装流程。
    ///     <paramref name="gameVersion" /> 是用于解析下载地址和加载器适配的版本号，
    ///     <paramref name="instanceId" /> 是实际落盘的实例标识（同版本第二份实例会带副本后缀）。
    /// </summary>
    private async void StartDownload(string gameVersion, string instanceId, bool wantLevi, string displayName)
    {
        if (!_downloading.Add(instanceId)) return;
        var started = false;
        Refresh();

        try
        {
            var info = await ModDownload.GetBedrockDownloadUrlsAsync(gameVersion);
            if (info is null || info.Value.Urls.Count == 0)
            {
                ModBase.Log($"[Download] 无法解析基岩版 {gameVersion} 的下载地址", ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Download.Bedrock.ResolveFailed", gameVersion));
                return;
            }

            var (urls, md5, buildType) = info.Value;
            var isGdk = buildType.Equals("GDK", StringComparison.OrdinalIgnoreCase);
            var saveDir = ModBedrockUwp.GetVersionDirectory(ModBedrockInstance.VersionsDirectory, instanceId);
            Directory.CreateDirectory(saveDir);
            var extension = isGdk ? ".msixvc" : ".appx";
            var savePath = Path.Combine(saveDir, "Minecraft_Bedrock_" + instanceId + extension);

            var downloadFile = BedrockDownload.CreatePackage(urls, savePath, md5);

            var name = Lang.Text("Download.Bedrock.TaskName") + " " + displayName;
            var downloadTask = new LoaderDownload(name, new List<DownloadFile> { downloadFile }) { ProgressWeight = 3 };

            var cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            string? loaderIssue = null;
            string? installedDir = null;
            ModBedrockLeviLamina.LeviLaminaPackageSet? leviPackages = null;
            string? leviCacheDirectory = null;
            var finished = false;
            var withLevi = isGdk && wantLevi;

            void FinishTask()
            {
                if (finished) return;
                finished = true;
                cancellation.Dispose();
                _downloading.Remove(instanceId);
                if (leviCacheDirectory is not null)
                {
                    try { if (Directory.Exists(leviCacheDirectory)) Directory.Delete(leviCacheDirectory, true); }
                    catch (Exception ex) { ModBase.Log(ex, "[Download] 清理 LeviLamina 缓存失败", ModBase.LogLevel.Debug); }
                }
                ModBase.RunInUi(Refresh);
            }

            // 阶段顺序：先下载 LeviLamina（带进度）→ 下载游戏本体 → 解包安装本体 → 安装已下载好的 LeviLamina
            var stages = new List<ModLoader.LoaderBase>();

            if (withLevi)
            {
                stages.Add(new ModLoader.LoaderTask<string, string>(
                    Lang.Text("Download.Bedrock.DownloadingLoader"), task =>
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        leviCacheDirectory = Path.Combine(Path.GetTempPath(), $"pcl-levilamina-{Guid.NewGuid():N}");
                        // 副本标识带后缀，加载器版本必须按原始游戏版本号解析
                        leviPackages = ModBedrockLeviLamina.Download(gameVersion, leviCacheDirectory,
                            progress => task.Progress = Math.Clamp(progress, 0d, 1d), token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw new ModBase.CancelledException();
                    }
                    catch (Exception ex)
                    {
                        // 加载器下载失败不拦住游戏本体，后面照常下载安装，任务结束时统一提示
                        loaderIssue = ex.Message;
                        task.CompletionWarning = ex.Message;
                        ModBase.Log(ex, "LeviLamina 下载失败", ModBase.LogLevel.Debug);
                    }
                }) { ProgressWeight = 1 });
            }

            stages.Add(downloadTask);

            if (isGdk)
            {
                stages.Add(new ModLoader.LoaderTask<string, string>(
                    Lang.Text("Bedrock.Modpack.InstallingGame", displayName), task =>
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        using var deployment = BedrockAppxDeployment.Reserve();
                        installedDir = ModBedrockInstall.InstallGdk(savePath, ModBedrockInstance.VersionsDirectory,
                            instanceId, (_, done, total) =>
                            {
                                if (total > 0) task.Progress = Math.Clamp((double)done / total, 0, 1);
                            }, token);
                        task.output = installedDir;
                        ModBase.Log($"[Download] 基岩版 {instanceId} 已解包安装: {installedDir}", ModBase.LogLevel.Normal);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw new ModBase.CancelledException();
                    }
                }) { ProgressWeight = 4 });
            }

            if (withLevi)
            {
                stages.Add(new ModLoader.LoaderTask<string, string>(
                    Lang.Text("Bedrock.Modpack.InstallingLoader"), task =>
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        // 下载阶段失败时没有包可装，提示已经由 loaderIssue 记录
                        if (leviPackages is null) return;
                        var gameDirectory = task.input as string ?? installedDir ?? saveDir;
                        var leviVersion = ModBedrockLeviLamina.InstallDownloaded(gameDirectory, gameVersion,
                            leviPackages, token);
                        ModBase.Log($"[Download] LeviLamina {leviVersion} 已随版本安装", ModBase.LogLevel.Normal);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw new ModBase.CancelledException();
                    }
                    catch (Exception ex)
                    {
                        // 游戏本体已经装好，加载器失败只警告，不算整个任务失败
                        loaderIssue = ex.Message;
                        task.CompletionWarning = ex.Message;
                        ModBase.Log(ex, "LeviLamina 安装失败", ModBase.LogLevel.Debug);
                    }
                }) { ProgressWeight = 1, ShowProgressPercentage = false });
            }

            var combo = new ModLoader.LoaderCombo<string>(name, stages);
            combo.OnStateChangedUi += (_, state, _) =>
            {
                if (state is not (ModBase.LoadState.Finished or ModBase.LoadState.Failed or ModBase.LoadState.Aborted))
                    return;
                if (state is ModBase.LoadState.Aborted) cancellation.Cancel();
                FinishTask();
                if (state is ModBase.LoadState.Finished)
                {
                    // 安装完成后再写显示名：解包事务可能整体替换版本目录，提前写会被清掉
                    try
                    {
                        ModBedrockInstance.SetDisplayName(ModBedrockInstance.VersionsDirectory, instanceId, displayName);
                    }
                    catch (Exception ex)
                    {
                        ModBase.Log(ex, $"[Download] 写入基岩版实例名称失败：{instanceId}", ModBase.LogLevel.Debug);
                    }
                    BedrockLaunchSession.Current.NotifyLibraryChanged();
                    if (loaderIssue is not null)
                        HintService.Hint(Lang.Text("Download.Bedrock.LoaderIssue", displayName, loaderIssue),
                            HintType.Warning);
                    else
                        HintService.Hint(
                            Lang.Text(withLevi ? "Download.Bedrock.InstalledLoader" : "Download.Bedrock.Installed",
                                displayName), HintType.Success);
                }
                else if (state is ModBase.LoadState.Failed)
                {
                    HintService.Hint(Lang.Text("Download.Bedrock.Failed", combo.Error?.Message ?? ""), HintType.Error);
                }
            };

            ModLoader.LoaderTaskbarAdd(combo);
            combo.Start();
            started = true;
            HintService.Hint(Lang.Text("Download.Bedrock.Started", displayName));
            ModBase.Log($"[Download] 基岩版下载任务已添加: {instanceId}（{gameVersion}，{urls.Count} 个源）", ModBase.LogLevel.Normal);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"基岩版 {instanceId} 下载失败", ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Download.Bedrock.Failed", ex.Message));
        }
        finally
        {
            if (!started && _downloading.Remove(instanceId)) Refresh();
        }
    }

    private void Refresh() => Apply(ModDownload.dlBedrockChannelListLoader.output);
}
