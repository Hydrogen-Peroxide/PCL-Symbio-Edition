using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PCL.Core.App;
using PCL.Core.App.Essentials;
using PCL.Core.App.Localization;
using PCL.Network;
using PCL.Network.Loaders;

namespace PCL;

/// <summary>Owns Bedrock detection, registration, installation and launch state independently of the desktop pages.</summary>
internal sealed class BedrockLaunchSession
{
    internal static BedrockLaunchSession Current { get; } = new();
    private BedrockLaunchSession() { }
    internal event Action? StateChanged;
    internal event Action? LibraryChanged;
    internal event Action? LaunchStarted;
    internal event Action<bool, string>? LaunchFinished;
    internal event Action<string>? LogLine;
    internal event Action? CatalogRequested;
    private readonly HashSet<string> installingVersions = [];
    internal IReadOnlySet<string> InstallingVersions => installingVersions;
    private string? _registeredVersionId;
    private bool _switchingVersion, _isStorePackage, _isGdkPortable, _launching, _detecting;
    private int _launchGeneration;
    internal bool IsLaunching => _launching;
    internal bool IsWaitingForWindow { get; private set; }
    internal bool IsSwitching => _switchingVersion;
    internal bool IsStorePackage => _isStorePackage;
    internal bool IsPortable => _isGdkPortable;
    internal string? RegisteredVersionId => _registeredVersionId;
    internal bool CanExecute => Enabled && !_launching && !_switchingVersion && installingVersions.Count == 0;
    internal bool IsBedrockInstalled { get; private set; }
    internal string? BedrockVersion { get; private set; }
    internal string? BedrockInstallPath { get; private set; }
    internal double Progress { get; private set; }
    internal string Status { get; private set { field = value; NotifyStateChanged(); } } = "";
    internal string Detail { get; private set { field = value; NotifyStateChanged(); } } = "";
    internal string InstalledVersionText { get; private set { field = value; NotifyStateChanged(); } } = "";
    internal string LaunchText { get; private set { field = value; NotifyStateChanged(); } } = "";
    private bool _modFailurePromptShown;
    private bool Enabled { get; set { field = value; NotifyStateChanged(); } } = true;
    private static string BedrockVersionsDir => ModBedrockInstance.VersionsDirectory;

    internal bool IsImporting { get; private set; }
    private bool preparingModpack;

    internal void ImportPackage(string sourcePath)
    {
        if (IsImporting) return;


        Status = Lang.Text("Bedrock.Import.Importing");
        Detail = Path.GetFileName(sourcePath);
        IsImporting = true;
        NotifyStateChanged();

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
                    NotifyLibraryChanged();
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
                    Status = Lang.Text("Bedrock.Import.Failed");
                    Detail = ex.Message;
                });
            }
            finally
            {
                ModBase.RunInUi(() => { IsImporting = false; NotifyStateChanged(); });
            }
        });
    }

    /// <summary>
    ///     导入 Round Studio 基岩版整合包规范 v2（.mcpint / .zip）。
    ///     按 pack.json 下载对应基岩版并安装，随后安装 LeviLamina 客户端（若整合包声明）、
    ///     拉取缺失的 ll.mods / dll.mods 模组本体、铺放配置与资源包并选中整合包实例。
    /// </summary>
    internal async Task ImportModpackV2Async(string sourcePath)
    {
        if (preparingModpack || IsImporting || installingVersions.Count > 0) return;

        preparingModpack = true;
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
            preparingModpack = false;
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

        var needsLevi = modManifest.LlmMods.Count > 0 || modManifest.CoreLeviLaminaVersion is not null ||
                        !string.IsNullOrWhiteSpace(modManifest.MinLeviLaminaVersion);

        if (IsImporting || installingVersions.Count > 0) return;
        var download = BedrockDownload.CreatePackage(urls.Value.Urls, packagePath, urls.Value.Md5);
        var downloadTask = new LoaderDownload(Lang.Text("Bedrock.Modpack.DownloadingVersion", versionKey),
            new List<DownloadFile> { download }) { ProgressWeight = 3 };
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        // 取消会先让任务变为终态。安装线程仍持有实例时，必须等它退出再解锁。
        int installState = 0;
        bool finished = false;
        string? loaderIssue = null;

        void FinishImport()
        {
            if (finished) return;
            finished = true;
            cancellation.Dispose();
            IsImporting = false;
            installingVersions.Remove(versionId);
            RefreshLaunchAvailability();
            NotifyLibraryChanged();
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
                        Status = title;
                        Detail = description;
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
                        if (!token.IsCancellationRequested) Detail = msg;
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
            BedrockModpackV2.TrySaveIcon(sourcePath, versionId, out _);

            ModBase.Log(
                $"[Bedrock] 整合包铺放完成：模组文件 {mods}（补拉 {fetched}）、包 {packs}、存档 {worlds}，目录 {extractDir}",
                ModBase.LogLevel.Normal);

            ModBase.RunInUiWait(() =>
            {
                token.ThrowIfCancellationRequested();
                if (buildType == "GDK")
                    ActivateGdkVersion(versionId, extractDir, launchAfterActivate: false);
                else
                    BedrockVersion = versionId;
                Config.Launch.BedrockSelectedVersion = versionId;
                var completed = Lang.Text(loaderIssue is null ? "Bedrock.Modpack.Success" : "Bedrock.Modpack.MissingLoader",
                    pack.Name);
                Status = completed;
                Detail = loaderIssue ?? extractDir;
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
                    Status = Lang.Text("Bedrock.Import.Failed");
                    Detail = failure;
                    HintService.Hint(failure, HintType.Error);
                    break;
                case ModBase.LoadState.Aborted:
                    cancellation.Cancel();
                    Status = Lang.Text("Bedrock.Modpack.Cancelled", pack.Name);
                    Detail = "";
                    if (Interlocked.Exchange(ref installState, 2) == 1) return;
                    break;
                case ModBase.LoadState.Finished:
                    NotifyLibraryChanged();
                    HintService.Hint(Status, loaderIssue is null ? HintType.Success : HintType.Warning);
                    break;
                default:
                    return;
            }

            FinishImport();
        };

        IsImporting = true;
        installingVersions.Add(versionId);
        try
        {
            Status = Lang.Text("Bedrock.Modpack.Installing", pack.Name);
            Detail = Lang.Text("Bedrock.Modpack.DownloadingVersion", versionKey);
            RefreshLaunchAvailability();
            NotifyLibraryChanged();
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
    private static string? TryReadPackageIdentityVersion(string path) =>
        ModBedrockGdk.IsGdkPackage(path) ? null : BedrockLibraryScanner.ReadPackage(path)?.Version;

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

            var versions = BedrockVersionCatalog.Versions;
            if (versions is not null)
            {
                foreach (var node in versions)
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

    internal void CopyVersion(string versionId, string newVersionId)
    {
        var displayName = ModBedrockInstance.GetDisplayName(BedrockVersionsDir, versionId);
        if (!installingVersions.Add(newVersionId)) return;
        RefreshLaunchAvailability();
        Status = Lang.Text("Bedrock.Local.Copying");
        Detail = Lang.Text("Bedrock.Local.CopyingDetail", displayName);

        Task.Run(() =>
        {
            try
            {
                ModBedrockInstance.CopyPortableInstance(BedrockVersionsDir, versionId, newVersionId,
                    text => ModBase.RunInUi(() => Detail = text));
                ModBedrockLoader.SetLoader(newVersionId, ModBedrockLoader.GetLoader(versionId));

                ModBase.Log($"[Bedrock] 已复制实例: {versionId} -> {newVersionId}",
                    ModBase.LogLevel.Normal,
                    userSummary: Lang.Text("Bedrock.Local.Copied", newVersionId));
                ModBase.RunInUi(() =>
                {
                    Status = Lang.Text("Bedrock.Local.Copied", newVersionId);
                    Detail = Lang.Text("Bedrock.Local.CopiedDetail", newVersionId);
                });
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "复制基岩版实例失败",
                    ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Bedrock.Local.CopyFailed", ex.Message));
                ModBase.RunInUi(() =>
                {
                    Status = Lang.Text("Bedrock.Local.CopyFailed", ex.Message);
                    Detail = "";
                });
            }
            finally
            {
                ModBase.RunInUi(() =>
                {
                    installingVersions.Remove(newVersionId);
                    RefreshLaunchAvailability();
                    NotifyLibraryChanged();
                });
            }
        });
    }

    private void WriteLog(string text, bool failed = false)
    {
        LaunchLogBuffer.Bedrock.Append(McLogFilter.FilterUserName(text, '*'),
            failed ? GameLogLevel.Error : GameLogLevel.Info);
        LogLine?.Invoke(text);
    }
    private void NotifyStateChanged() => StateChanged?.Invoke();
    internal void NotifyLibraryChanged()
    {
        UpdateInstalledVersionId();
        LibraryChanged?.Invoke();
        NotifyStateChanged();
    }
    internal void ClearInstallation() => ApplyInstallationState(null, null, null);

    internal IReadOnlyList<string> RegisteredLibraries { get; private set; } = [];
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
            Status = Lang.Text("Bedrock.Install.DeploymentPending");
            Detail = Lang.Text("Bedrock.Install.DeploymentWaiting");
            ModBase.Log("[Bedrock] " + Detail, ModBase.LogLevel.Hint, userSummary: Detail);
        });
    }

    private void InvalidateRegistration()
    {
        // 超时后部署可能才完成，不能让超时前启动的检测把旧目录重新写回来。
        _detectionGeneration++;
        _detecting = false;
        _registeredVersionId = null;
        RegisteredLibraries = [];
        if (!_isGdkPortable) ApplyInstallationState(null, null, null);
    }

    public void DetectBedrockInstallation()
    {
        if (_detecting) return;
        if (_launching || _switchingVersion || installingVersions.Count != 0 ||
            !BedrockAppxDeployment.TrySnapshot(out var deploymentGeneration))
        {
            QueueRegistrationScan();
            return;
        }
        _detecting = true;
        var generation = _detectionGeneration;

        var versions = BedrockVersionsDir;
        _ = Task.Run(() =>
        {
            var packages = new List<BedrockLibraryScanner.Registration>();
            BedrockLocalInstance? portable = null;
            try
            {
                packages = BedrockLibraryScanner.Registrations();
            }
            catch (Exception ex)
            {
                ModBase.Log($"[Bedrock] 查询系统安装失败：{ex.Message}", ModBase.LogLevel.Debug);
            }

            try
            {
                if (packages.Count == 0)
                    portable = ModBedrockInstance.GetInstances(versions).FirstOrDefault(item => item.IsGdk && !item.IsPackageOnly);
            }
            catch (Exception ex)
            {
                ModBase.Log($"[Bedrock] 查询便携版失败：{ex.Message}", ModBase.LogLevel.Debug);
            }

            ModBase.RunInUi(() =>
            {
                if (generation != _detectionGeneration) return;
                _detecting = false;
                if (_launching || _switchingVersion || installingVersions.Count != 0 ||
                    !BedrockAppxDeployment.IsCurrent(deploymentGeneration))
                {
                    QueueRegistrationScan();
                    return;
                }
                if (!ModBedrockFolders.SamePath(versions, BedrockVersionsDir))
                {
                    DetectBedrockInstallation();
                    return;
                }

                RegisteredLibraries = packages.Select(item => BedrockLibraryScanner.LibraryForRegistration(item.Directory))
                    .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var registered = packages.FirstOrDefault();
                ApplyInstallationState(registered?.Directory ?? portable?.Directory,
                    registered?.Version ?? portable?.Id, registered?.Signature);
            });
        });
    }

    // 等待提示不拥有按钮状态，完成或失败时都以仍在执行的任务为准。
    private void RefreshLaunchAvailability()
    {
        Enabled = installingVersions.Count == 0 && !_switchingVersion && !_launching;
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

            Status = Lang.Text("Bedrock.Status.Detected");
            Detail = Lang.Text("Bedrock.Status.CopyPathHint");
            InstalledVersionText = string.IsNullOrEmpty(bedrockVersion)
                ? "Minecraft Bedrock Edition"
                : Lang.Text("Bedrock.Status.Version", bedrockVersion);
            LaunchText = Lang.Text("Bedrock.Action.Launch");
        }
        else
        {

            Status = Lang.Text("Bedrock.Status.NotFound");
            Detail = Lang.Text("Bedrock.Status.DownloadOrImportHint");
            InstalledVersionText = Lang.Text("Bedrock.Status.NotInstalled");
            LaunchText = Lang.Text("Bedrock.Action.Download");
        }

        RefreshLaunchAvailability();
        // 检测结果会影响「已安装」标记，重新渲染本地版本行
        NotifyLibraryChanged();
        
        // 同步刷新左侧页面的状态，否则左侧会一直停留在检测前的“未检测到”
        NotifyStateChanged();
    }

    internal static bool IsGdkVersion(string versionId) =>
        BedrockLibraryScanner.Find(BedrockVersionsDir, versionId)?.IsGdk == true;

    private static bool IsPortableGdkPath(string path) => ModBedrockGdk.IsGdkBuild(path);

    internal static string? FindPortableGdkDirectory(string versionId) =>
        BedrockLibraryScanner.Find(BedrockVersionsDir, versionId) is { IsGdk: true, IsPackageOnly: false } game
            ? game.Directory : null;

    internal void RequestLaunch()
    {
        if (!CanExecute) return;
        var selected = ModBedrockInstance.GetSelectedInstance();
        if (selected != null)
        {
            LaunchLocalVersion(selected.Id);
            return;
        }

        if (!IsBedrockInstalled)
        {
            // 尚未检测到安装（或检测仍在后台进行），刷新一次检测并引导到下载列表
            DetectBedrockInstallation();
            CatalogRequested?.Invoke();
            return;
        }

        LaunchLogBuffer.Bedrock.Begin("");
        LaunchBedrock();
    }

    /// <summary>开始显示启动进度条，并禁用启动按钮直到本次启动结束。</summary>
    private void BeginLaunchProgress(string detail)
    {
        _launching = true;
        _launchGeneration++;
        IsWaitingForWindow = false;
        Progress = .02;
        RefreshLaunchAvailability();
        Status = Lang.Text("Bedrock.Status.Launching");
        Detail = detail;
        WriteLog(Status + " " + detail);
        LaunchStarted?.Invoke();
        NotifyStateChanged();
    }

    /// <summary>推进到实际阶段进度（只会前进），可在后台线程调用。</summary>
    private void SetLaunchStage(double progress, string? detail = null, bool waitingForWindow = false)
    {
        ModBase.RunInUi(() =>
        {
            if (!_launching) return;
            IsWaitingForWindow = waitingForWindow;
            Progress = Math.Clamp(Math.Max(Progress, progress), 0, 1);
            if (detail is not null)
            {
                Detail = detail;
                WriteLog(detail);
            }
            else NotifyStateChanged();
        });
    }

    /// <summary>结束本次启动：成功时先补满进度条再收起，失败时立即收起并显示错误。</summary>
    private void EndLaunchProgress(bool success, string status, string detail) =>
        EndLaunchProgress(success, status, detail, cancelled: false);

    private void EndLaunchProgress(bool success, string status, string detail, bool cancelled)
    {
        ModBase.RunInUi(() =>
        {
            IsWaitingForWindow = false;
            Status = status;
            Detail = detail;
            WriteLog(string.IsNullOrWhiteSpace(detail) ? status : status + "：" + detail, !success && !cancelled);
            if (!cancelled) TelemetryService.RecordLaunchFinished("bedrock", "other", success, null);
            LaunchFinished?.Invoke(success, detail);
            var generation = ++_launchGeneration;
            if (!success) { Finish(); return; }
            Progress = 1;
            NotifyStateChanged();
            _ = Task.Delay(700).ContinueWith(_ => ModBase.RunInUi(Finish));
            void Finish()
            {
                if (generation != _launchGeneration) return;
                _launching = false;
                RefreshLaunchAvailability();
                NotifyStateChanged();
            }
        });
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
    }

    /// <summary>
    ///     启动流程提前退出（找不到安装包等）时收起进度条。
    ///     不收起的话浮层会一直转圈，看起来就像「点了启动没反应」。
    /// </summary>
    private void AbortLaunch(string status, string detail)
    {
        EndLaunchProgress(false, status, detail);
    }

    private void ReportWindowWait(int seconds) => ModBase.RunInUi(() =>
    {
        if (_launching && IsWaitingForWindow)
            Detail = Lang.Text("Bedrock.Launch.Stage.WaitingElapsed", seconds);
    });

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

        BedrockLaunchDiagnostics.BeginLaunch();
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

                    var loader = ModBedrockLoader.GetLoader(version);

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
                        // 明确失败，而不是悄悄用系统账号启动——那正是「进游戏还是本机账号」的成因
                        ModBase.Log(ex, "准备基岩版账号会话失败", ModBase.LogLevel.Hint,
                            userSummary: Lang.Text("Bedrock.Account.SessionExpired"));
                        throw new InvalidOperationException(Lang.Text("Bedrock.Account.SessionExpired"), ex);
                    }

                    var useBLoader = loader == ModBedrockLoader.BLoader || xuserSession is not null;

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
                        loaderSupportsActivation: loader != ModBedrockLoader.LeviLamina);
                    if (xuserSession is not null)
                        ModBase.Log("[Bedrock] 由启动器直接启动 GDK，以满足 Xbox 会话的父进程校验");
                    var beforeRegistration = register ? BedrockWindowMonitor.CaptureGameProcesses() : null;
                    string? registeredAppId = null;
                    var registeredProcess = register
                        ? TryLaunchGdkRegistered(installPath, version, out cancelLaunch, out registeredAppId)
                        : null;

                    if (cancelLaunch)
                    {
                        EndLaunchProgress(false, Lang.Text("Minecraft.Launch.Cancelled"), "", cancelled: true);
                        return;
                    }

                    if (registeredProcess is null && registeredAppId != null)
                    {
                        // 系统已接受包激活，无法读取主模块时仍需等待应用标识，不能再启动第二份游戏。
                        SetLaunchStage(0.6, Lang.Text("Bedrock.Launch.Stage.WaitingWindow"), waitingForWindow: true);
                    }
                    else if (registeredProcess is not null)
                    {
                        var mods = ModBedrockGdk.GetMods(installPath, version, xuserSession: null);
                        if (mods.Count > 0)
                            registeredProcess = ModBedrockMods.AttachToExistingProcess(registeredProcess, mods);

                        process = registeredProcess;
                        SetLaunchStage(0.6, Lang.Text("Bedrock.Launch.Stage.WaitingWindow"), waitingForWindow: true);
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
                            installPath, beforeRegistration, registeredAppId, installPath,
                            game => HomePlayHistory.Track(game, version, true))) return;

                    // 进程句柄统一在 finally 中回收，隔离还原由后端负责

                    ModBase.Log($"[Bedrock] 正在启动 GDK 版本: {installPath}", ModBase.LogLevel.Normal);
                    SetLaunchStage(0.9);
                    EndLaunchProgress(true, Lang.Text("Bedrock.Status.Launched"), installPath);
                    PromptModFailureIfNeeded(launchFailed: false);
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
                        instancePath, beforeActivation, activatedAppId, targetDirectory,
                        game => HomePlayHistory.Track(game, version, true))) return;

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
                PromptModFailureIfNeeded(launchFailed: true);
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

    private void PromptModFailureIfNeeded(bool launchFailed)
    {
        if (_modFailurePromptShown || !BedrockLaunchDiagnostics.ShouldSuggest(launchFailed)) return;
        var gameDirectory = _isGdkPortable ? BedrockInstallPath : FindPortableGdkDirectory(BedrockVersion ?? "");
        if (string.IsNullOrWhiteSpace(gameDirectory)) return;
        var suggestion = BedrockModFailureDiagnostics.Suggest(gameDirectory, LaunchLogBuffer.Bedrock.ReadCurrentLines());
        if (suggestion is null) return;
        var names = string.Join("\n", suggestion.Mods.Select(mod => $"• {mod.Name}"));
        ModBase.RunInUi(() =>
        {
            if (_modFailurePromptShown) return;
            _modFailurePromptShown = true;
            var go = ModMain.MyMsgBox(
                Lang.Text("Bedrock.Launch.ModsFailedBody", names + "\n\n" + suggestion.Reason),
                Lang.Text("Bedrock.Launch.ModsFailedTitle"),
                Lang.Text("Bedrock.Launch.ModsFailedOpen"), Lang.Text("Common.Action.Cancel"), isWarn: true);
            _modFailurePromptShown = false;
            if (go == 1) ModMain.frmBedrockInstanceLeft?.PageChange(FormMain.PageSubType.BedrockDllMods);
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

    /// <summary>
    ///     以注册方式启动 GDK 版本，等价于 BedrockBoot 的 RegisterPackageAsync + 开发部署。
    ///     直接运行 Minecraft.Windows.exe 没有包身份与商店授权，游戏会按试用版处理并要求解锁完整游戏；
    ///     注册后的包以开发部署身份运行，可直接进入完整游戏。无法启动时返回 null，由调用方退回直接启动。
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
                if (!BedrockDeveloperModePrompt.CanRegister(out cancelLaunch)) return null;

                SetLaunchStage(0.35, Lang.Text("Bedrock.Launch.Stage.Register"));

                var registered = TryRegisterGdkManifest(manifestPath, identityName, extractDir);
                if (!registered && !IsManifestEdited(manifestPath))
                {
                    // 部分旧清单缺少开发部署所需的受信任能力，先按原清单注册，失败后再改写重试。
                    var signaturePath = Path.Combine(extractDir, "AppxSignature.p7x");
                    if (File.Exists(signaturePath)) File.Delete(signaturePath);

                    ModBedrockUwp.EditManifest(extractDir, $"Minecraft {versionId}");
                    ModBase.Log("[Bedrock] 已改写 GDK 清单以支持注册启动", ModBase.LogLevel.Normal);
                    registered = TryRegisterGdkManifest(manifestPath, identityName, extractDir);
                }

                if (!registered)
                {
                    ModBase.Log("[Bedrock] 注册 GDK 版本失败或未能确认注册位置，改用直接启动",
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

            var packageProcess = ModBedrockGdk.FindProcessByPath(extractDir, TimeSpan.FromSeconds(30));
            if (packageProcess is null)
            {
                ModBase.Log("[Bedrock] 包激活后未按路径匹配进程，继续核对应用标识", ModBase.LogLevel.Hint);
                return null;
            }

            ModBase.Log($"[Bedrock] 正在以注册方式启动 GDK 版本 {versionId}", ModBase.LogLevel.Normal);
            return packageProcess;
        }
        catch (Exception ex) when (ex is not BedrockAppxDeployment.DeploymentTimeoutException)
        {
            ModBase.Log(ex, "以注册方式启动 GDK 版本时出现异常", ModBase.LogLevel.Hint);
            return null;
        }
    }

    private bool TryRegisterGdkManifest(string manifestPath, string identityName, string extractDir)
    {
        var result = BedrockAppxDeployment.Register(manifestPath);
        if (!result.Succeeded) ModBase.Log($"[Bedrock] GDK 注册失败: {result.Error}", ModBase.LogLevel.Normal);

        // 不仅要命令成功，还要确认注册确实落在当前目录，而不是被商店版或其它目录抢占。
        return result.Succeeded && IsRegisteredFromDirectory(identityName, extractDir);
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
    ///     判断当前安装的基岩版是否由启动器从某个本地版本注册而来。
    ///     兼容两种布局：extracted\&lt;版本号&gt;（含包束多出来的 inner）与版本目录本身。
    /// </summary>
    internal void UpdateInstalledVersionId()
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
            var game = BedrockLibraryScanner.Find(root, segment);
            if (game is { IsPackageOnly: false } && ModBedrockFolders.SamePath(game.Directory, installPath))
                _registeredVersionId = segment;
        }
        catch
        {
            // 路径异常时忽略，仅影响「已安装」标记
        }
    }

    private static (string? Directory, string? Manifest) FindExtractedVersion(string versionId)
    {
        var game = BedrockLibraryScanner.Find(BedrockVersionsDir, versionId);
        if (game is not { IsPackageOnly: false, IsGdk: false }) return (null, null);
        return (game.Directory, Path.Combine(game.Directory, "AppxManifest.xml"));
    }

    /// <summary>
    ///     启动指定本地版本，并把它记为当前选中版本（之后「启动基岩版」会跟随）。
    /// </summary>
    internal void LaunchLocalVersion(string versionId)
    {
        if (_switchingVersion || BedrockAppxDeployment.IsBusy)
        {
            ModBase.Log($"[Bedrock] 上一个版本切换还没结束，忽略本次启动请求（{versionId}）",
                ModBase.LogLevel.Hint,
                userSummary: BedrockAppxDeployment.BusyMessage);
            return;
        }

        LaunchLogBuffer.Bedrock.Begin(Path.Combine(BedrockVersionsDir, versionId));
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

        var instance = BedrockLibraryScanner.Find(BedrockVersionsDir, versionId);
        if (instance == null)
        {
            AbortLaunch(Lang.Text("Bedrock.Status.LaunchFailed"), Lang.Text("Bedrock.Local.PackageMissing"));
            return;
        }

        if (instance.IsGdk)
        {
            if (instance.Package != null)
                StartInstall(instance.Package, versionId, launchAfterInstall: true);
            else
                ActivateGdkVersion(versionId, instance.Directory);
            return;
        }

        // 已经是当前注册的版本，直接启动
        if (string.Equals(_registeredVersionId, versionId, StringComparison.OrdinalIgnoreCase))
        {
            SelectVersion(versionId);
            ReleaseLaunchGate();
            LaunchBedrock();
            return;
        }

        _switchingVersion = true;
        Status = Lang.Text("Bedrock.Status.Switching");
        Detail = Lang.Text("Bedrock.Status.SwitchingDetail", versionId);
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
                    var file = instance.Package ?? BedrockLibraryScanner.FindPackage(BedrockVersionsDir, versionId, false)?.Package;
                    if (file == null)
                        throw new InvalidOperationException(registrationError ?? Lang.Text("Bedrock.Local.SwitchFailed", versionId));
                    InstallWithRegister(file, versionId);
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
                    NotifyLibraryChanged();
                    return;
                }

                IsBedrockInstalled = true;
                BedrockInstallPath = installedPath;
                BedrockVersion = versionId;
                _isStorePackage = false;
                // 刚刚注册的是 UWP 包，不能再按 GDK 便携版直接跑主程序
                _isGdkPortable = false;
                _registeredVersionId = versionId;
                InstalledVersionText = Lang.Text("Bedrock.Status.Version", BedrockVersion ?? "");
                SelectVersion(versionId);
                NotifyLibraryChanged();
                // 左侧状态栏也同步显示切换后的版本
                NotifyStateChanged();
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
    internal void ActivateGdkVersion(string versionId, string extractDir, bool launchAfterActivate = true)
    {
        IsBedrockInstalled = true;
        BedrockInstallPath = extractDir;
        BedrockVersion = versionId;
        _isStorePackage = false;
        _isGdkPortable = true;
        InstalledVersionText = Lang.Text("Bedrock.Status.Version", BedrockVersion ?? "");

        InstalledVersionText = Lang.Text("Bedrock.Status.Version", versionId);
        SelectVersion(versionId);
        NotifyLibraryChanged();
        NotifyStateChanged();
        ReleaseLaunchGate();
        // 切换实例时只应用选择，不立刻启动
        if (launchAfterActivate) LaunchBedrock();
    }

    /// <summary>记住选中的版本，重启启动器后「启动基岩版」仍会跟随它。</summary>
    internal void SelectVersion(string versionId)
    {
        Config.Launch.BedrockSelectedVersion = versionId;
        ModBedrockInstance.SelectedVersionId = versionId;
        NotifyStateChanged();
    }

    internal void StartInstall(string filePath, string versionId, bool launchAfterInstall = false)
    {
        if (BedrockAppxDeployment.IsBusy)
        {
            var message = BedrockAppxDeployment.BusyMessage;
            ModBase.Log("[Bedrock] " + message, ModBase.LogLevel.Hint, userSummary: message);
            if (launchAfterInstall) AbortLaunch(Lang.Text("Bedrock.Status.LaunchFailed"), message);
            return;
        }
        if (installingVersions.Contains(versionId))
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

        installingVersions.Add(versionId);
        RefreshLaunchAvailability();
        NotifyLibraryChanged();

        Status = Lang.Text("Bedrock.Install.Installing");
        Detail = Lang.Text("Bedrock.Install.InstallingVersion", versionId);

        InstallBedrockPackage(filePath, versionId, migrateStore);

    }

    /// <summary>
    ///     GDK 版安装：解包 .msixvc 到独立目录后直接可运行，不做系统包注册。
    /// </summary>
    private void StartInstallGdk(string filePath, string versionId, bool launchAfterInstall = false)
    {
        if (installingVersions.Contains(versionId))
            return;

        // 构建未内置 CIK 时直接提示，避免先结束进程、清空目录再抛出异常
        if (!ModBedrockGdk.HasContentKey(filePath))
        {
            ModBase.Log($"[Bedrock] 当前构建未内置 GDK 内容密钥（CIK），无法解包: {filePath}",
                ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Bedrock.Gdk.CikMissing"));
            Status = Lang.Text("Bedrock.Install.Failed");
            Detail = Lang.Text("Bedrock.Gdk.CikMissing");
            if (launchAfterInstall) AbortLaunch(Lang.Text("Bedrock.Install.Failed"), Lang.Text("Bedrock.Gdk.CikMissing"));
            return;
        }

        installingVersions.Add(versionId);
        RefreshLaunchAvailability();
        NotifyLibraryChanged();

        Status = Lang.Text("Bedrock.Gdk.Extracting");
        Detail = Lang.Text("Bedrock.Gdk.ExtractingDetail", versionId);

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
                            ModBase.RunInUi(() => Detail =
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
                    InstalledVersionText = Lang.Text("Bedrock.Status.Version", BedrockVersion ?? "");

                    Status = Lang.Text("Bedrock.Gdk.Extracted");
                    Detail = Lang.Text("Bedrock.Status.CopyPathHint");
                    InstalledVersionText = Lang.Text("Bedrock.Status.Version", versionId);
                    LaunchText = Lang.Text("Bedrock.Action.Launch");
                    NotifyLibraryChanged();
                    NotifyStateChanged();
                };
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "GDK 版本解包失败",
                    ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Bedrock.Gdk.ExtractFailed", versionId, ex.Message));

                completed = () =>
                {
                    Status = Lang.Text("Bedrock.Install.Failed");
                    Detail = Lang.Text("Bedrock.Install.FailedHint", filePath);
                    if (launchAfterInstall) AbortLaunch(Lang.Text("Bedrock.Install.Failed"), ex.Message);
                };
            }
            finally
            {
                ModBase.RunInUi(() =>
                {
                    installingVersions.Remove(versionId);
                    // 连续启动必须在自己的安装任务移除后执行，其他任务仍参与按钮状态判断。
                    RefreshLaunchAvailability();
                    completed?.Invoke();
                    NotifyLibraryChanged();
                });
            }
        });
    }

    internal static bool IsPackageFileName(string fileName) =>
        !string.IsNullOrEmpty(fileName) && BedrockLibraryScanner.IsPackage(fileName);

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
                    Status = Lang.Text("Bedrock.Install.CheckingEnvironment");
                    Detail = Lang.Text("Bedrock.Install.CheckingDependencies");
                });

                // 结束正在运行的基岩版，避免文件被占用
                ModBedrockUwp.StopMinecraftProcesses();

                // 参考 BedrockBoot：安装前补齐安装包 Manifest 声明的 VCLibs / .NET Native 等 UWP 依赖
                await ModBedrockUwp.EnsureDependenciesAsync(filePath).ConfigureAwait(false);

                ModBase.RunInUi(() =>
                {
                    Status = Lang.Text("Bedrock.Install.Installing");
                    Detail = Lang.Text("Bedrock.Install.InstallingVersion", versionId);
                });

                // 商店版是「已打包」版本，未打包的旧版本无法覆盖注册（0x80073CFB）。
                // 先备份应用数据再完整卸载，安装完成后恢复；开发者注册版则可以直接覆盖注册。
                if (migrateStore)
                {
                    ModBase.Log("[Bedrock] 检测到商店版基岩版，先备份应用数据并完整卸载", ModBase.LogLevel.Normal);
                    ModBase.RunInUi(() =>
                    {
                        Status = Lang.Text("Bedrock.Install.SavingData");
                        Detail = Lang.Text("Bedrock.Install.SavingDataDetail");
                    });
                    dataBackup = ModBedrockUwp.BackupPackageData(versionId,
                        text => ModBase.RunInUi(() => Detail = text));
                    ModBase.RunInUi(() =>
                    {
                        Status = Lang.Text("Bedrock.Install.Replacing");
                        Detail = Lang.Text("Bedrock.Install.PreservingData");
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
                            Status = Lang.Text("Bedrock.Install.Replacing");
                            Detail = Lang.Text("Bedrock.Install.PreservingData");
                        });
                        ModBedrockUwp.UninstallPreservingData();
                    }, dataBackup, () =>
                    {
                        ModBase.Log($"[Bedrock] 正在恢复商店版数据: {dataBackup}", ModBase.LogLevel.Normal);
                        ModBase.RunInUi(() =>
                        {
                            Status = Lang.Text("Bedrock.Install.RestoringData");
                            Detail = Lang.Text("Bedrock.Install.RestoringDataDetail");
                        });
                    });

                ModBase.Log($"[Bedrock] 安装完成: {versionId}",
                    ModBase.LogLevel.Normal,
                    userSummary: Lang.Text("Bedrock.Install.SuccessSummary", versionId));

                ModBase.RunInUi(() =>
                {
                    Status = Lang.Text("Bedrock.Install.Success");
                    Detail = Lang.Text("Bedrock.Install.InstalledVersion", versionId);
                    LaunchText = Lang.Text("Bedrock.Action.Launch");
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
                    Status = Lang.Text("Bedrock.Install.Cancelled");
                    Detail = ex.Message;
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
                    Status = Lang.Text("Bedrock.Install.Failed");
                    Detail = timedOut ? ex.Message : Lang.Text("Bedrock.Install.FailedHint", filePath);
                });
            }
            finally
            {
                ModBase.RunInUi(() =>
                {
                    installingVersions.Remove(versionId);
                    RefreshLaunchAvailability();
                    NotifyLibraryChanged();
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

}
