using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using PCL.Core.IO.Net.Http;

namespace PCL;

/// <summary>
///     按游戏版本自动下载安装 LeviLamina 客户端。
///     不再依赖 lip：直接读取发布标签里的 lip.toml 依赖清单，按 GitHub Release 下载
///     LeviLamina / PreLoader / CrashLogger / 运行时数据，释放到对应目录；
///     PreLoader 交给常驻的 BLoader 在游戏入口前加载，不再用 PeEditor 给游戏 exe 打补丁。
/// </summary>
internal static class ModBedrockLeviLamina
{
    private const string ReleaseApi = "https://api.github.com/repos/LiteLDev/LeviLamina/releases?per_page=100";

    /// <summary>
    ///     必须固定 lip 版本：0.41 起 lip 只管理服务端工作区，插件安装仍走 0.34.x 这一代 lip。
    /// </summary>
    private const string LipVersion = "0.34.9";
    private const string LipApi = $"https://api.github.com/repos/LiteLDev/lip/releases/tags/v{LipVersion}";
    private const string LipVersionMarker = "lip.version";

    // lip 0.34.x 的运行时配置（%APPDATA%\lip\liprc.json），用镜像替换默认的直连 GitHub / proxy.golang.org
    private const string LipConfigFile = "liprc.json";
    private const string LipConfigUuid = "289f771f-2c9a-4d73-9f3f-8492495a924d";
    private const string LipGithubProxy = "https://gh-proxy.com/https://github.com/";
    private const string LipGoModuleProxy = "https://goproxy.cn";

    /// <summary>
    ///     GitHub 直连与公共加速镜像，按顺序尝试。留空字符串表示直连。
    ///     国内网络直连 release 资源经常卡在 TLS 握手直到超时，因此每一路都要有独立的超时限制。
    /// </summary>
    private static readonly string[] DownloadMirrors =
    [
        "",
        "https://gh-proxy.com/",
        "https://ghproxy.net/"
    ];

    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DownloadAttemptTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DownloadTotalTimeout = TimeSpan.FromSeconds(90);
    // 运行时数据接近 50 MB，给每次镜像尝试和总耗时留足余量
    private static readonly TimeSpan PackageDownloadAttemptTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PackageDownloadTotalTimeout = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(20);

    /// <summary>
    ///     git 克隆时如果文件不再增长，说明连接已经卡死（换镜像、被限速断开都会这样）。
    ///     lip 自己不会超时，会一直挂着，所以这里主动判定并在无进展 3 分钟后中止。
    /// </summary>
    private static readonly TimeSpan CloneStallTimeout = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan CloneCheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>同一时刻只允许一个 lip 进程：并发跑会互相踩 lip 的缓存和临时目录。</summary>
    private static readonly object LipGate = new();

    /// <summary>同一时刻只允许一个"确保 LeviLamina 已安装"的流程，避免连点启动时重复克隆整份仓库。</summary>
    private static readonly object InstallGate = new();

    /// <summary>发布列表会被下载页反复查询，短时间缓存避免每次都请求 GitHub API。</summary>
    private static readonly object ReleaseCacheGate = new();
    private static readonly TimeSpan ReleaseCacheDuration = TimeSpan.FromMinutes(10);
    private static JsonArray? _releaseCache;
    private static DateTime _releaseFetchedAt;

    internal static string GetLipDirectory() => Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, ".minecraft", "bedrock", "tools", "lip");

    internal static string GetLipPath() => Path.Combine(GetLipDirectory(), "lip.exe");

    private static string GetMarkerPath(string gameDirectory) => Path.Combine(gameDirectory, ".pcl-levilamina.json");

    /// <summary>该游戏目录是否已按指定版本安装 LeviLamina。</summary>
    internal static bool IsInstalled(string gameDirectory, string version)
    {
        try
        {
            if (!File.Exists(Path.Combine(gameDirectory, "mods", "LeviLamina", "LeviLamina.dll"))) return false;
            var marker = GetMarkerPath(gameDirectory);
            if (!File.Exists(marker)) return false;
            var node = JsonNode.Parse(File.ReadAllText(marker));
            return string.Equals(node?["version"]?.ToString(), version, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>实例里记录的 LeviLamina 版本（以 mods\LeviLamina\LeviLamina.dll 存在为准）；没有则返回 null。</summary>
    internal static string? GetRecordedVersion(string gameDirectory)
    {
        try
        {
            if (!File.Exists(Path.Combine(gameDirectory, "mods", "LeviLamina", "LeviLamina.dll"))) return null;
            var marker = GetMarkerPath(gameDirectory);
            if (!File.Exists(marker)) return null;
            return JsonNode.Parse(File.ReadAllText(marker))?["version"]?.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>当前游戏版本是否有对应的 LeviLamina 客户端构建；没有时返回 null。</summary>
    internal static string? ResolveVersion(string gameVersion)
    {
        var series = GetSeries(gameVersion);
        if (series is null) return null;
        return FindRelease(GetReleases(CancellationToken.None), series);
    }

    /// <summary>
    ///     当前游戏版本是否有适配的 LeviLamina 客户端构建。
    ///     网络等异常导致无法判断时返回 null，由调用方决定是置灰还是放行。
    /// </summary>
    internal static bool? IsVersionSupported(string gameVersion)
    {
        var series = GetSeries(gameVersion);
        if (series is null) return false;
        try
        {
            return FindRelease(GetReleases(CancellationToken.None), series) is not null;
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 检查 LeviLamina 适配版本失败：{Describe(ex)}", ModBase.LogLevel.Debug);
            return null;
        }
    }

    private static JsonArray GetReleases(CancellationToken token)
    {
        lock (ReleaseCacheGate)
        {
            if (_releaseCache is not null && DateTime.UtcNow - _releaseFetchedAt < ReleaseCacheDuration)
                return _releaseCache;
        }

        var json = GetString(ReleaseApi, token, ApiTimeout);
        if (JsonNode.Parse(json) is not JsonArray releases)
            throw new InvalidDataException("LeviLamina 版本列表格式不正确。");

        lock (ReleaseCacheGate)
        {
            _releaseCache = releases;
            _releaseFetchedAt = DateTime.UtcNow;
        }
        return releases;
    }

    private static string? FindRelease(JsonArray releases, string series)
    {
        string? best = null;
        Version? bestVersion = null;
        foreach (var release in releases)
        {
            var tag = release?["tag_name"]?.ToString();
            if (tag is null || !tag.StartsWith("v", StringComparison.Ordinal)) continue;
            if (!Version.TryParse(tag[1..], out var version)) continue;
            if ($"{version.Major}.{version.Minor}" != series) continue;
            if (bestVersion is not null && version <= bestVersion) continue;
            bestVersion = version;
            best = tag[1..];
        }

        return best;
    }

    /// <summary>
    ///     确保指定游戏目录已安装合适的 LeviLamina 客户端；返回实际安装的版本。
    ///     不支持的版本、下载失败会抛出异常，由调用方决定是否退回原版启动。<br/>
    ///     同一时刻只跑一个安装流程：连点启动时第二个请求会等第一个装完，而不是重复下载。
    /// </summary>
    internal static string EnsureInstalled(string gameDirectory, string gameVersion, CancellationToken token = default)
    {
        lock (InstallGate)
        {
            // 排队期间可能已经被别的线程装好了，进来先复查
            var installed = GetRecordedVersion(gameDirectory);
            if (installed is not null && GetSeries(installed) == GetSeries(gameVersion))
            {
                PrepareBLoaderPreloader(gameDirectory);
                return installed;
            }

            var version = EnsureInstalledCore(gameDirectory, gameVersion, token);
            PrepareBLoaderPreloader(gameDirectory);
            return version;
        }
    }

    /// <summary>
    ///     让常驻的 BLoader 只负责加载 LeviLamina 的 PreLoader：
    ///     还原被 lip 的 PeEditor 打补丁过的 Minecraft.Windows.exe，把 PreLoader.dll 放到 mods\PreLoader\，
    ///     并写入 BLoader 专用的 bloader.json（type=preloader-bootstrap）。
    ///     BLoader 只对 PreLoader.dll 执行一次 LoadLibrary，之后由 PreLoader 扫描 mods\ 加载
    ///     type=preload-native 的 LeviLamina，LeviLamina 再管理自己的模组。
    ///     清单不能用 manifest.json，否则 LeviLamina 会把 PreLoader 当成自己的模组并报无法识别的类型。
    /// </summary>
    internal static void PrepareBLoaderPreloader(string gameDirectory)
    {
        try
        {
            RestorePatchedExecutable(gameDirectory);

            var modsDirectory = Path.Combine(gameDirectory, "mods", "PreLoader");
            var targetDll = Path.Combine(modsDirectory, "PreLoader.dll");
            var rootDll = Path.Combine(gameDirectory, "PreLoader.dll");
            if (!File.Exists(targetDll))
            {
                if (!File.Exists(rootDll)) return;
                Directory.CreateDirectory(modsDirectory);
                File.Move(rootDll, targetDll, true);
            }
            else if (File.Exists(rootDll))
            {
                // lip 重新安装会再次落一份根目录的 PreLoader.dll，清掉避免两处并存
                File.Delete(rootDll);
            }

            var descriptor = new JsonObject
            {
                ["name"] = "PreLoader",
                ["entry"] = "PreLoader.dll",
                ["type"] = "preloader-bootstrap"
            };
            // 版本优先用安装时记下的 PreLoader 包版本（和 BMCBL 一样取 lip 包版本）；
            // PreLoader.dll 本身不带版本资源，退回文件版本只对少数构建有效
            var version = GetPreLoaderVersion(gameDirectory, targetDll);
            if (!string.IsNullOrWhiteSpace(version)) descriptor["version"] = version;
            var text = descriptor.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var descriptorPath = Path.Combine(modsDirectory, "bloader.json");
            if (!File.Exists(descriptorPath) || File.ReadAllText(descriptorPath) != text)
                File.WriteAllText(descriptorPath, text);
            // 旧版本写的 manifest.json 会被 LeviLamina 当成模组扫描并报无法识别的类型。
            // 只删能确认是 PreLoader 自己写的描述符，认不出的文件留着并提示，避免误删用户内容
            var legacyManifest = Path.Combine(modsDirectory, "manifest.json");
            if (File.Exists(legacyManifest))
            {
                if (IsOwnedPreLoaderDescriptor(legacyManifest)) File.Delete(legacyManifest);
                else ModBase.Log($"[Bedrock] {legacyManifest} 不是 PreLoader 的描述符，保留不动", ModBase.LogLevel.Hint);
            }
            ModBase.Log($"[Bedrock] 已为 BLoader 准备 PreLoader 预加载：{targetDll}", ModBase.LogLevel.Debug);
        }
        catch (Exception ex)
        {
            // 准备失败时仍保留已打补丁的 exe 作为回退，不阻止游戏启动
            ModBase.Log(ex, "[Bedrock] 准备 BLoader PreLoader 失败", ModBase.LogLevel.Hint);
        }
    }

    /// <summary>
    ///     该 manifest.json 是否确实是 PreLoader 自己的描述符（而不是别的模组的清单）。
    ///     判定条件与 BMCBL 的 preloader_descriptor 一致，只有确认归属才允许删除。
    /// </summary>
    private static bool IsOwnedPreLoaderDescriptor(string path)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject node) return false;
            var name = node["name"]?.ToString();
            var entry = node["entry"]?.ToString();
            var type = node["type"]?.ToString();
            return name is "PreLoader" or "LeviLamina PreLoader"
                   && string.Equals(entry, "PreLoader.dll", StringComparison.OrdinalIgnoreCase)
                   && type is "preload" or "preload-native" or "preloader-bootstrap";
        }
        catch
        {
            return false;
        }
    }

    /// <summary>PreLoader 的包版本：优先读安装标记里的记录，没有再退回 PreLoader.dll 的文件版本。</summary>
    private static string? GetPreLoaderVersion(string gameDirectory, string dllPath)
    {
        try
        {
            var marker = GetMarkerPath(gameDirectory);
            if (File.Exists(marker))
            {
                var recorded = JsonNode.Parse(File.ReadAllText(marker))?["preloaderVersion"]?.ToString();
                if (!string.IsNullOrWhiteSpace(recorded)) return recorded;
            }
        }
        catch
        {
            // 标记损坏时继续退回文件版本
        }
        var fileVersion = FileVersionInfo.GetVersionInfo(dllPath).FileVersion;
        return string.IsNullOrWhiteSpace(fileVersion) ? null : fileVersion;
    }

    /// <summary>还原 lip 安装时 PeEditor 打补丁前的游戏主程序（.bak 是 PeEditor 留下的原始备份）。</summary>
    private static void RestorePatchedExecutable(string gameDirectory)
    {
        var exePath = Path.Combine(gameDirectory, "Minecraft.Windows.exe");
        var backupPath = exePath + ".bak";
        if (!File.Exists(backupPath)) return;
        if (File.Exists(exePath)) File.Delete(exePath);
        File.Move(backupPath, exePath);
        ModBase.Log("[Bedrock] 已还原游戏主程序，改由 BLoader 加载 PreLoader", ModBase.LogLevel.Normal);
    }

    private static string EnsureInstalledCore(string gameDirectory, string gameVersion, CancellationToken token)
    {
        // 实例里已经装过同系列的客户端时直接用记录里的版本：装插件不必每次都联网查版本，
        // 网络不稳时也不会因为查版本失败而装不了插件。
        var recorded = GetRecordedVersion(gameDirectory);
        if (recorded is not null && GetSeries(recorded) == GetSeries(gameVersion)) return recorded;

        var cacheDirectory = Path.Combine(Path.GetTempPath(), $"pcl-levilamina-{Guid.NewGuid():N}");
        try
        {
            var packages = Download(gameVersion, cacheDirectory, null, token);
            return InstallDownloaded(gameDirectory, gameVersion, packages, token);
        }
        finally
        {
            try { if (Directory.Exists(cacheDirectory)) Directory.Delete(cacheDirectory, true); }
            catch (Exception ex) { ModBase.Log(ex, "[Bedrock] 清理 LeviLamina 缓存失败", ModBase.LogLevel.Debug); }
        }
    }

    /// <summary>已下载到缓存目录的单个 LeviLamina 安装包及其释放位置。</summary>
    internal sealed record LeviLaminaArchive(string Label, string ArchivePath, bool IsDirectory, string EntryOrPrefix,
        string TargetPath, string? PackageVersion = null);

    /// <summary>下载完成、等待释放到游戏目录的 LeviLamina 安装包集合。</summary>
    internal sealed record LeviLaminaPackageSet(string Version, IReadOnlyList<LeviLaminaArchive> Archives,
        string? PreLoaderVersion = null);

    private sealed record ArchivePlan(string Label, string Url, string FileName, bool IsDirectory, string EntryOrPrefix,
        string TargetPath, Func<ZipArchive, bool> Validate, string? PackageVersion = null);

    /// <summary>
    ///     只下载 LeviLamina 客户端与依赖压缩包到缓存目录，不接触游戏目录，便于在下载任务里先于游戏本体完成下载。
    ///     <paramref name="onProgress" /> 报告 0~1 的整体下载进度。
    /// </summary>
    internal static LeviLaminaPackageSet Download(string gameVersion, string cacheDirectory,
        Action<double>? onProgress = null, CancellationToken token = default)
    {
        string version;
        try
        {
            version = ResolveVersion(gameVersion)
                      ?? throw new InvalidOperationException(
                          $"当前游戏版本 {gameVersion} 暂无 LeviLamina 客户端支持，DLL 模组无法加载。" +
                          "请先在下载页安装受支持的基岩版版本（如 26.40 / 26.51 / 26.60）。");
        }
        catch (Exception ex) when (ex is not InvalidOperationException and not OperationCanceledException)
        {
            throw new IOException($"获取 LeviLamina 版本列表失败（{Describe(ex)}），请检查网络后重试。", ex);
        }

        var plans = BuildArchivePlans(version, token);
        Directory.CreateDirectory(cacheDirectory);
        var archives = new List<LeviLaminaArchive>(plans.Count);
        for (var i = 0; i < plans.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var plan = plans[i];
            var index = i;
            var archivePath = Path.Combine(cacheDirectory, plan.FileName);
            DownloadZip(plan.Url, archivePath, plan.Validate, plan.Label,
                PackageDownloadAttemptTimeout, PackageDownloadTotalTimeout, token,
                (received, total) =>
                {
                    if (total <= 0) return;
                    onProgress?.Invoke(Math.Clamp((index + (double)received / total) / plans.Count, 0d, 1d));
                });
            archives.Add(new LeviLaminaArchive(plan.Label, archivePath, plan.IsDirectory, plan.EntryOrPrefix,
                plan.TargetPath, plan.PackageVersion));
            onProgress?.Invoke((double)(index + 1) / plans.Count);
        }

        var preLoaderVersion = plans.FirstOrDefault(plan => plan.PackageVersion is not null)?.PackageVersion;
        return new LeviLaminaPackageSet(version, archives, preLoaderVersion);
    }

    /// <summary>
    ///     把 Download 得到的压缩包释放到游戏目录并写好版本标记；返回实际安装的版本。
    ///     已装过同系列版本时跳过释放，只补齐 BLoader 的 PreLoader 配置。
    /// </summary>
    internal static string InstallDownloaded(string gameDirectory, string gameVersion,
        LeviLaminaPackageSet packages, CancellationToken token = default)
    {
        lock (InstallGate)
        {
            var installed = GetRecordedVersion(gameDirectory);
            if (installed is not null && GetSeries(installed) == GetSeries(gameVersion))
            {
                PrepareBLoaderPreloader(gameDirectory);
                return installed;
            }

            if (!IsInstalled(gameDirectory, packages.Version))
            {
                // 只有解包完成的 GDK 客户端才有 Minecraft.Windows.exe；只给 msixvc 时没有可安装的客户端目录
                if (!File.Exists(Path.Combine(gameDirectory, "Minecraft.Windows.exe")))
                    throw new InvalidOperationException(
                        $"「{gameVersion}」还没有安装完成（目录中找不到 Minecraft.Windows.exe）。" +
                        "请先在「启动 → 基岩版」里完成该版本的安装，再安装 LeviLamina。");

                ModBase.Log($"[Bedrock] 正在安装 LeviLamina {packages.Version} 及运行时依赖...", ModBase.LogLevel.Normal);
                foreach (var archive in packages.Archives)
                {
                    token.ThrowIfCancellationRequested();
                    var target = Path.Combine(gameDirectory, archive.TargetPath);
                    using var zip = ZipFile.OpenRead(archive.ArchivePath);
                    if (archive.IsDirectory) ExtractZipDirectory(zip, archive.EntryOrPrefix, target, token);
                    else ExtractZipFile(zip, archive.EntryOrPrefix, target);
                }

                if (!File.Exists(Path.Combine(gameDirectory, "mods", "LeviLamina", "LeviLamina.dll")))
                    throw new InvalidDataException("LeviLamina 安装完成，但没有找到 mods\\LeviLamina\\LeviLamina.dll。");
                if (!File.Exists(Path.Combine(gameDirectory, "mods", "PreLoader", "PreLoader.dll")))
                    throw new InvalidDataException("LeviLamina 依赖清单中没有可用的 PreLoader，无法准备 BLoader 预加载。");

                Directory.CreateDirectory(Path.GetDirectoryName(GetMarkerPath(gameDirectory))!);
                var marker = new JsonObject { ["version"] = packages.Version };
                // 记下 PreLoader 的包版本，BLoader 的 bloader.json 用它填 version（PreLoader.dll 没有版本资源）
                if (!string.IsNullOrWhiteSpace(packages.PreLoaderVersion))
                    marker["preloaderVersion"] = packages.PreLoaderVersion;
                File.WriteAllText(GetMarkerPath(gameDirectory), marker.ToJsonString());
                ModBase.Log($"[Bedrock] LeviLamina {packages.Version} 安装完成", ModBase.LogLevel.Normal);
            }

            PrepareBLoaderPreloader(gameDirectory);
            return packages.Version;
        }
    }

    /// <summary>按 lip.toml 的 client 依赖列出要下载的压缩包；PeEditor 不再需要（由 BLoader 加载 PreLoader）。</summary>
    private static List<ArchivePlan> BuildArchivePlans(string version, CancellationToken token)
    {
        var plans = new List<ArchivePlan>
        {
            new($"LeviLamina {version}",
                $"https://github.com/LiteLDev/LeviLamina/releases/download/v{version}/levilamina-v{version}-client-release-windows-x64.zip",
                $"levilamina-{version}-client.zip", true, "LeviLamina/", Path.Combine("mods", "LeviLamina"),
                archive => archive.GetEntry("LeviLamina/LeviLamina.dll") is not null)
        };

        var dependencies = ResolveClientDependencies(version, token);
        foreach (var (packageId, constraint) in dependencies)
        {
            var name = packageId[(packageId.LastIndexOf('/') + 1)..];
            if (string.Equals(name, "PeEditor", StringComparison.OrdinalIgnoreCase)) continue;

            var packageVersion = ResolveDependencyVersion(packageId, constraint, token);
            switch (name.ToLowerInvariant())
            {
                case "preloader":
                {
                    var url = $"https://github.com/LiteLDev/PreLoader/releases/download/v{packageVersion}/preloader-v{packageVersion}-windows-x64.zip";
                    plans.Add(new ArchivePlan($"PreLoader {packageVersion}", url, $"preloader-{packageVersion}.zip",
                        false, "bin/PreLoader.dll", Path.Combine("mods", "PreLoader", "PreLoader.dll"),
                        archive => archive.GetEntry("bin/PreLoader.dll") is not null, packageVersion));
                    break;
                }
                case "crashlogger":
                {
                    var url = $"https://github.com/LiteLDev/CrashLogger/releases/download/v{packageVersion}/CrashLogger-windows-x64.zip";
                    plans.Add(new ArchivePlan($"CrashLogger {packageVersion}", url, $"crashlogger-{packageVersion}.zip",
                        false, "CrashLogger.exe", Path.Combine("mods", "LeviLamina", "CrashLogger.exe"),
                        archive => archive.GetEntry("CrashLogger.exe") is not null));
                    break;
                }
                case "levilamina-loc":
                {
                    var url = $"https://github.com/LiteLDev/levilamina-loc/archive/refs/tags/v{packageVersion}.zip";
                    var prefix = $"levilamina-loc-{packageVersion}/lang/";
                    plans.Add(new ArchivePlan($"levilamina-loc {packageVersion}", url, $"levilamina-loc-{packageVersion}.zip",
                        true, prefix, Path.Combine("mods", "LeviLamina", "lang"),
                        archive => archive.Entries.Any(entry =>
                            entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                            !entry.FullName.EndsWith('/'))));
                    break;
                }
                case "bedrock-runtime-data":
                {
                    var url = $"https://github.com/LiteLDev/bedrock-runtime-data/releases/download/v{packageVersion}/bedrock-runtime-data-v{packageVersion}-windows-x64.zip";
                    plans.Add(new ArchivePlan($"bedrock-runtime-data {packageVersion}", url,
                        $"bedrock-runtime-data-{packageVersion}.zip", false, "bedrock_runtime_data",
                        "bedrock_runtime_data",
                        archive => archive.GetEntry("bedrock_runtime_data") is not null));
                    break;
                }
                default:
                    ModBase.Log($"[Bedrock] 跳过未支持的 LeviLamina 依赖：{packageId}@{packageVersion}", ModBase.LogLevel.Hint);
                    break;
            }
        }

        return plans;
    }

    /// <summary>读取 LeviLamina 发布标签里的 lip.toml，解析 client 变体声明的依赖版本。</summary>
    private static Dictionary<string, string> ResolveClientDependencies(string version, CancellationToken token)
    {
        var api = $"https://api.github.com/repos/LiteLDev/LeviLamina/contents/lip.toml?ref=v{Uri.EscapeDataString(version)}";
        var json = GetString(api, token, ApiTimeout);
        var content = JsonNode.Parse(json)?["content"]?.ToString();
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidDataException($"无法读取 LeviLamina {version} 的依赖清单（lip.toml）。");

        string toml;
        try
        {
            toml = Encoding.UTF8.GetString(Convert.FromBase64String(content));
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("LeviLamina 依赖清单（lip.toml）内容无法解码。", ex);
        }

        var dependencies = ParseClientDependencies(toml);
        if (dependencies.Count == 0)
            throw new InvalidDataException($"LeviLamina {version} 的依赖清单里没有 client 变体依赖。");
        return dependencies;
    }

    /// <summary>从 lip.toml 中只取 side = "client" 变体的 [variants."".deps] 列表。</summary>
    private static Dictionary<string, string> ParseClientDependencies(string toml)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? side = null;
        var inDeps = false;
        foreach (var rawLine in toml.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("[[variants.", StringComparison.Ordinal))
            {
                side = null;
                inDeps = false;
                continue;
            }

            if (line.StartsWith("[variants.", StringComparison.Ordinal))
            {
                inDeps = line.EndsWith(".deps]", StringComparison.Ordinal) && side == "client";
                continue;
            }

            if (line.StartsWith('['))
            {
                inDeps = false;
                continue;
            }

            if (line.StartsWith("side", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, "^side\\s*=\\s*\"([^\"]+)\"");
                if (match.Success) side = match.Groups[1].Value;
                continue;
            }

            if (!inDeps) continue;
            var dependency = Regex.Match(line, "^\"([^\"]+)\"\\s*=\\s*\"([^\"]*)\"");
            if (dependency.Success) result[dependency.Groups[1].Value] = dependency.Groups[2].Value;
        }

        return result;
    }

    /// <summary>把依赖声明的版本约束（如 1.4.* 或 26.60.5-client.22）解析成实际发布版本。</summary>
    private static string ResolveDependencyVersion(string packageId, string constraint, CancellationToken token)
    {
        var trimmed = constraint.Trim();
        if (trimmed.Length == 0)
            throw new InvalidDataException($"依赖 {packageId} 未声明版本。");

        if (!trimmed.Any(ch => ch is '*' or '>' or '<' or '=' or '^' or '~' or '|' or ','))
            return trimmed.TrimStart('v', 'V');

        var parts = packageId.Split('/');
        if (parts.Length < 3 || !string.Equals(parts[0], "github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"无法解析依赖地址：{packageId}");

        var api = $"https://api.github.com/repos/{parts[1]}/{parts[2]}/releases?per_page=100";
        var json = GetString(api, token, ApiTimeout);
        if (JsonNode.Parse(json) is not JsonArray releases)
            throw new InvalidDataException($"读取 {packageId} 版本列表失败。");

        string? best = null;
        Version? bestVersion = null;
        foreach (var release in releases)
        {
            var tag = release?["tag_name"]?.ToString();
            if (tag is null || !tag.StartsWith("v", StringComparison.Ordinal)) continue;
            var candidate = tag[1..];
            if (!MatchesConstraint(candidate, trimmed)) continue;
            if (ParseVersion(candidate) is not { } parsed) continue;
            if (bestVersion is not null && parsed <= bestVersion) continue;
            bestVersion = parsed;
            best = candidate;
        }

        return best ?? throw new InvalidDataException($"找不到满足 {packageId} {trimmed} 的发布版本。");
    }

    private static bool MatchesConstraint(string version, string constraint)
        => constraint.EndsWith(".*", StringComparison.Ordinal)
            ? version.StartsWith(constraint[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(version, constraint, StringComparison.OrdinalIgnoreCase);

    private static Version? ParseVersion(string version)
    {
        // 形如 26.60.5-client.22：只取前面的数字部分比较大小
        var core = version.Split('-', '+')[0];
        return Version.TryParse(core, out var parsed) ? parsed : null;
    }

    private static void ExtractZipFile(ZipArchive archive, string entryName, string destinationPath)
    {
        var entry = archive.GetEntry(entryName)
                    ?? throw new InvalidDataException($"压缩包中缺少 {entryName}。");
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        entry.ExtractToFile(destinationPath, true);
    }

    private static void ExtractZipDirectory(ZipArchive archive, string prefix, string destinationDirectory,
        CancellationToken token)
    {
        var root = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(root);
        var extracted = 0;
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.FullName.EndsWith('/')) continue;
            token.ThrowIfCancellationRequested();

            var relative = entry.FullName[prefix.Length..].Replace('/', Path.DirectorySeparatorChar);
            var target = Path.GetFullPath(Path.Combine(root, relative));
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"压缩包条目越出目标目录：{entry.FullName}");

            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            entry.ExtractToFile(target, true);
            extracted++;
        }

        if (extracted == 0)
            throw new InvalidDataException($"压缩包中缺少 {prefix} 目录内容。");
    }

    /// <summary>供模组下载页调用：确保 lip 就绪后在指定目录执行 lip 命令。</summary>
    internal static (int ExitCode, string Output) RunLipCommand(string arguments, string workingDirectory,
        CancellationToken token = default, Action<string>? onLine = null)
    {
        return RunLip(EnsureLip(token), arguments, workingDirectory, token, onLine);
    }

    /// <summary>
    ///     确保 lip.exe 可用，且是本类固定的客户端可用版本（见 <see cref="LipVersion"/>）。
    ///     目录里已有的旧版（例如被更新到 0.41 的版本）必须替换，否则客户端安装会被拒绝。
    /// </summary>
    private static string EnsureLip(CancellationToken token)
    {
        // 不管 lip.exe 是否已就绪都要保证配置里带镜像，否则它可能直接 git clone github.com 卡死
        EnsureLipConfig();

        var lipPath = GetLipPath();
        var directory = GetLipDirectory();
        var markerPath = Path.Combine(directory, LipVersionMarker);
        if (File.Exists(lipPath))
        {
            try
            {
                if (File.ReadAllText(markerPath).Trim() == LipVersion) return lipPath;
            }
            catch
            {
                // 标记文件缺失或损坏时按需要重新下载处理
            }

            ModBase.Log($"[Bedrock] 现有 lip 版本不适用，重新下载 {LipVersion}", ModBase.LogLevel.Normal);
        }

        Directory.CreateDirectory(directory);

        var json = GetString(LipApi, token, ApiTimeout);
        var node = JsonNode.Parse(json) ?? throw new InvalidDataException("无法读取 lip 发布信息。");
        var asset = node["assets"]?.AsArray()
            .FirstOrDefault(a => a?["name"]?.ToString().EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase) == true);
        var url = asset?["browser_download_url"]?.ToString()
                  ?? throw new InvalidDataException("lip 发布页中未找到 win-x64 压缩包。");

        var archivePath = Path.Combine(Path.GetTempPath(), $"lip-{Guid.NewGuid():N}.zip");
        try
        {
            DownloadZip(url, archivePath, archive => archive.GetEntry("lip.exe") is not null, "lip",
                DownloadAttemptTimeout, DownloadTotalTimeout, token);
            using var archive = ZipFile.OpenRead(archivePath);
            var entry = archive.GetEntry("lip.exe")
                        ?? throw new InvalidDataException("lip 压缩包中缺少 lip.exe。");
            entry.ExtractToFile(lipPath, true);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("下载到的 lip 安装包已损坏（可能是镜像返回了错误页面），请重试。", ex);
        }
        finally
        {
            try { File.Delete(archivePath); }
            catch (IOException ex) { ModBase.Log(ex, "[Bedrock] 清理 lip 临时文件失败", ModBase.LogLevel.Debug); }
        }

        File.WriteAllText(markerPath, LipVersion);
        ModBase.Log($"[Bedrock] lip {LipVersion} 已就绪: {lipPath}", ModBase.LogLevel.Normal);
        return lipPath;
    }

    /// <summary>
    ///     给 lip 0.34.x 写一份带镜像的 liprc.json（它读 %APPDATA%\lip\liprc.json）。
    ///     不写的话 lip 会直接 git clone github.com，在国内可能卡上几分钟甚至更久。
    ///     已经存在的字段一律保留，只补空。
    /// </summary>
    private static void EnsureLipConfig()
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "lip");
            var path = Path.Combine(directory, LipConfigFile);
            var config = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                : new JsonObject();

            var changed = false;
            if (config["format_version"]?.ToString() != "3")
            {
                config["format_version"] = 3;
                changed = true;
            }

            if (config["format_uuid"]?.ToString() != LipConfigUuid)
            {
                config["format_uuid"] = LipConfigUuid;
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(config["github_proxy"]?.ToString()))
            {
                config["github_proxy"] = LipGithubProxy;
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(config["go_module_proxy"]?.ToString()))
            {
                config["go_module_proxy"] = LipGoModuleProxy;
                changed = true;
            }

            if (!changed) return;

            Directory.CreateDirectory(directory);
            File.WriteAllText(path, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            ModBase.Log($"[Bedrock] 已写入 lip 镜像配置: {path}", ModBase.LogLevel.Debug);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 写入 lip 配置失败，将使用 lip 默认配置", ModBase.LogLevel.Debug);
        }
    }

    /// <summary>
    ///     依次尝试直连与各镜像下载 zip，并确认压缩包可用。超时产生的 TaskCanceledException 同样是
    ///     OperationCanceledException，但那是网络超时而非用户取消，必须继续回退到下一个源。
    /// </summary>
    private static void DownloadZip(string url, string path, Func<ZipArchive, bool> validate, string label,
        TimeSpan attemptTimeout, TimeSpan totalTimeout, CancellationToken token,
        Action<long, long>? onProgress = null)
    {
        var failures = new List<string>();
        var deadline = DateTime.UtcNow + totalTimeout;

        foreach (var mirror in DownloadMirrors)
        {
            token.ThrowIfCancellationRequested();
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.FromSeconds(3)) break;

            var target = mirror + url;
            var source = DescribeSource(target);
            var timeout = remaining < attemptTimeout ? remaining : attemptTimeout;

            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(timeout);
                BedrockDownload.DownloadArchiveAsync(target, path, attempt.Token, onProgress).GetAwaiter().GetResult();
                // 有些镜像会以 HTTP 200 返回错误页，确认压缩包可用后才结束换源。
                using var archive = ZipFile.OpenRead(path);
                if (!validate(archive))
                    throw new InvalidDataException($"{label} 压缩包内容不完整。");
                ModBase.Log($"[Bedrock] 已从 {source} 下载 {label} 安装包（{new FileInfo(path).Length / 1024} KB）",
                    ModBase.LogLevel.Debug);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                var reason = Describe(ex);
                failures.Add($"{source}: {reason}");
                ModBase.Log($"[Bedrock] 从 {source} 下载 {label} 失败（{reason}），尝试下一个源", ModBase.LogLevel.Normal);
            }
        }

        throw new IOException(failures.Count == 0
            ? $"下载 {label} 安装包失败：网络不可用，请检查网络后重试。"
            : $"下载 {label} 安装包失败，直连与镜像均不可用（{failures[^1]}），请检查网络后重试。");
    }

    private static string GetString(string url, CancellationToken token, TimeSpan timeout)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var response = HttpRequest.Create(url)
                .SendAsync(retryTimes: 0, cancellationToken: timeoutCts.Token)
                .GetAwaiter().GetResult();
            if (!response.IsSuccess)
                throw new IOException($"HTTP {(int)response.StatusCode}");
            return response.AsStringAsync(timeoutCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"等待 {timeout.TotalSeconds:N0} 秒未完成");
        }
    }

    private static string DescribeSource(string url)
        => url.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase) ? "GitHub 直连"
            : new Uri(url).Host.EndsWith("github.com", StringComparison.OrdinalIgnoreCase) ? "GitHub 直连"
            : new Uri(url).Host;

    private static string Describe(Exception ex)
    {
        // 异常信息可能带换行或很啰嗦，压成一行并截断，避免刷爆日志和提示框
        var message = ex.Message.Replace("\r", " ").Replace("\n", " ").Trim();
        return message.Length <= 80 ? message : message[..80] + "…";
    }

    private static (int ExitCode, string Output) RunLip(string lipPath, string arguments, string workingDirectory,
        CancellationToken token, Action<string>? onLine = null)
    {
        // 串行化：两个 lip 同时跑会抢同一份缓存和临时目录，还会把同一个仓库克隆两遍
        lock (LipGate)
        {
            token.ThrowIfCancellationRequested();
            ModBase.Log($"[Bedrock] lip {arguments}（{workingDirectory}）", ModBase.LogLevel.Normal);

            var startInfo = new ProcessStartInfo
            {
                FileName = lipPath,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = Process.Start(startInfo)
                                ?? throw new InvalidOperationException("无法启动 lip。");

            // lip 解析/下载依赖时可能长时间没有动静，把它的输出实时写进日志，方便判断卡在哪一步
            var output = new StringBuilder();
            var outputLock = new object();
            string? cloneDirectory = null;
            var cloneSize = -1L;
            var cloneLastGrowth = DateTime.UtcNow;

            void OnLine(string? line)
            {
                if (line is null) return;
                lock (outputLock) output.AppendLine(line);
                if (line.Length == 0) return;
                ModBase.Log($"[lip] {line}", ModBase.LogLevel.Debug);
                try
                {
                    onLine?.Invoke(line);
                }
                catch (Exception ex)
                {
                    ModBase.Log(ex, "[Bedrock] 处理 lip 输出回调时出错", ModBase.LogLevel.Debug);
                }

                // lip 克隆仓库时会打印 Cloning into '<目录>'，据此盯住克隆进度
                var marker = line.IndexOf("Cloning into '", StringComparison.Ordinal);
                if (marker < 0) return;
                var start = marker + "Cloning into '".Length;
                var end = line.LastIndexOf('\'');
                if (end <= start) return;
                cloneDirectory = line[start..end];
                cloneSize = -1;
                cloneLastGrowth = DateTime.UtcNow;
            }

            process.OutputDataReceived += (_, e) => OnLine(e.Data);
            process.ErrorDataReceived += (_, e) => OnLine(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var deadline = DateTime.UtcNow + InstallTimeout;
            var nextCloneCheck = DateTime.UtcNow + CloneCheckInterval;
            while (!process.WaitForExit(250))
            {
                if (token.IsCancellationRequested)
                {
                    // 保持安装锁直到 lip 退出，否则下次导入可能与残留进程同时写实例。
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    process.WaitForExit();
                    token.ThrowIfCancellationRequested();
                }

                // git 克隆被镜像卡住时 lip 自己不会超时，这里按"克隆目录不再变大"判定卡死
                if (DateTime.UtcNow >= nextCloneCheck)
                {
                    nextCloneCheck = DateTime.UtcNow + CloneCheckInterval;
                    if (cloneDirectory is { } directory)
                    {
                        var size = Math.Max(0, GetDirectorySize(directory));
                        if (size != cloneSize)
                        {
                            cloneSize = size;
                            cloneLastGrowth = DateTime.UtcNow;
                        }
                        else if (DateTime.UtcNow - cloneLastGrowth >= CloneStallTimeout)
                        {
                            ModBase.Log(
                                $"[Bedrock] git 克隆已经 {(int)(DateTime.UtcNow - cloneLastGrowth).TotalSeconds} 秒没有增长，判定卡死并中止",
                                ModBase.LogLevel.Hint);
                            try
                            {
                                process.Kill(true);
                            }
                            catch
                            {
                                // 结束失败也按卡死处理
                            }

                            process.WaitForExit(5000);
                            lock (outputLock)
                            {
                                return (-1, output + "\n[PCL] git 克隆长时间没有进展，已中止（可重试）");
                            }
                        }
                    }
                }

                if (DateTime.UtcNow < deadline) continue;
                try
                {
                    process.Kill(true);
                }
                catch
                {
                    // 忽略结束失败，交由下面的超时异常报告
                }

                throw new TimeoutException("lip 安装超时，请检查网络后重试。");
            }

            process.WaitForExit();
            lock (outputLock) return (process.ExitCode, output.ToString().Trim());
        }
    }

    /// <summary>目录总大小；目录还没建出来或读不到时返回 -1。</summary>
    private static long GetDirectorySize(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return -1;
            var total = 0L;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    total += file.Length;
                }
                catch
                {
                    // 文件刚好被 git 改名，忽略
                }
            }

            return total;
        }
        catch
        {
            return -1;
        }
    }

    private static string? GetSeries(string gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameVersion)) return null;
        var parts = gameVersion.Trim().Split('.');
        // Round Studio 规范与新版基岩版字符串写成「1.26.60.xxx」，LeviLamina 的系列号是「26.60」。
        if (parts.Length >= 3 && parts[0] == "1" && int.TryParse(parts[1], out var second) && second >= 20)
            return $"{parts[1]}.{parts[2]}";
        var match = Regex.Match(gameVersion, @"(\d+)\.(\d+)");
        return match.Success ? $"{match.Groups[1].Value}.{match.Groups[2].Value}" : null;
    }
}
