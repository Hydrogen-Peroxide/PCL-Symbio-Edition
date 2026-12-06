using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.Provision;

namespace PCL;

/// <summary>
///     Terracotta | 陶瓦联机（https://github.com/burningtnt/Terracotta，AGPL-3.0-or-later）的接入层。
///     启动器不链接、不修改它，只把玩家按需下载的官方发行二进制释放到缓存目录，
///     再用官方提供的 <c>--hmcl</c> 启动器协议（启动后写出端口文件）取到本地 HTTP 端口，
///     之后全部通过它自己的 HTTP API 交互。这样属于 AGPL 例外条款允许的用法。
/// </summary>
internal static class ModTerracotta
{
    private const string ExeName = "terracotta.exe";
    private const string RuntimeName = "VCRUNTIME140.DLL";

    // 官方 v0.4.2 windows-x86_64 发行包的校验值，下载和安装前后都要核对
    private const string ExeSha256 = "74C10568A7FEA9C1D38CF8D2D4CA90BAF1517F8E5A26C63D3349DB70BC449796";
    private const string RuntimeSha256 = "475AB98B7722E965BD38C8FA6ED23502309582CCF294FF1061CB290C7988F0D1";
    private const string ArchiveSha512 =
        "6A98F524D4F00373696517306AF8AA50D01D55CE4EADB27E9E4BC2F882707A0B5F20D5D4C33371D1459DCF5BF144FFED9BEB414202D9CCF32B11DBBFCF19D650";
    private const string ArchiveName = "terracotta-0.4.2-windows-x86_64-pkg.tar.gz";
    private const string ArchiveExeName = "terracotta-0.4.2-windows-x86_64.exe";

    private static readonly Uri[] DownloadUrls =
    [
        new("https://gitee.com/burningtnt/Terracotta/releases/download/v0.4.2/terracotta-0.4.2-windows-x86_64-pkg.tar.gz"),
        new("https://cnb.cool/HMCL-Terracotta/Terracotta/-/releases/download/v0.4.2/terracotta-0.4.2-windows-x86_64-pkg.tar.gz"),
        new("https://github.com/burningtnt/Terracotta/releases/download/v0.4.2/terracotta-0.4.2-windows-x86_64-pkg.tar.gz")
    ];

    private static readonly object Sync = new();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>联机运行时所在目录。</summary>
    internal static string InstallDirectory => Path.Combine(ModBase.pathTemp, "Cache", "Terracotta");

    internal static string ExePath => Path.Combine(InstallDirectory, ExeName);

    /// <summary>当前可用的本地端口；未运行时为 0。</summary>
    internal static int Port { get; private set; }

    internal static bool IsRunning => Port > 0;

    /// <summary>陶瓦自带的 Web 界面地址。</summary>
    internal static string WebUrl => IsRunning ? $"http://127.0.0.1:{Port}/" : string.Empty;

    /// <summary>陶瓦的源仓库，界面上用于标注来源与许可。</summary>
    internal const string ProjectUrl = "https://github.com/burningtnt/Terracotta";

    internal const string Version = "0.4.2";

    /// <summary>检查玩家已经下载的联机文件是否完整。</summary>
    internal static bool IsInstalled() =>
        HashMatches(ExePath, ExeSha256) &&
        HashMatches(Path.Combine(InstallDirectory, RuntimeName), RuntimeSha256);

    /// <summary>
    ///     按玩家选择下载并安装官方联机文件。发行包不随启动器分发，避免打开启动器就占用额外体积。
    /// </summary>
    internal static async Task<bool> EnsureInstalledAsync(IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (IsInstalled()) return true;

        Directory.CreateDirectory(InstallDirectory);
        var archivePath = Path.Combine(InstallDirectory, ArchiveName);

        try
        {
            using var downloader = new DownloadService(new HttpClient { Timeout = TimeSpan.FromMinutes(10) });
            foreach (var url in DownloadUrls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    DeleteIfExists(archivePath);
                    DeleteIfExists(archivePath + ".part");
                    await downloader.DownloadAsync(url, archivePath, progress: progress,
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    if (!HashMatchesSha512(archivePath, ArchiveSha512))
                        throw new InvalidDataException("陶瓦联机发行包校验失败。");

                    var stagingDirectory = Path.Combine(InstallDirectory, ".staging-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        Directory.CreateDirectory(stagingDirectory);
                        await using (var archive = File.OpenRead(archivePath))
                        await using (var gzip = new GZipStream(archive, CompressionMode.Decompress))
                            TarFile.ExtractToDirectory(gzip, stagingDirectory, overwriteFiles: true);

                        var downloadedExe = FindFile(stagingDirectory, ArchiveExeName);
                        var downloadedRuntime = FindFile(stagingDirectory, RuntimeName);
                        if (downloadedExe is null || downloadedRuntime is null ||
                            !HashMatches(downloadedExe, ExeSha256) ||
                            !HashMatches(downloadedRuntime, RuntimeSha256))
                            throw new InvalidDataException("陶瓦联机文件校验失败。");

                        InstallFile(downloadedExe, ExePath);
                        InstallFile(downloadedRuntime, Path.Combine(InstallDirectory, RuntimeName));
                        if (IsInstalled())
                        {
                            ModBase.Log("[Terracotta] 玩家选择下载的联机文件已安装", ModBase.LogLevel.Normal);
                            progress?.Report(1d);
                            return true;
                        }
                    }
                    finally
                    {
                        DeleteDirectory(stagingDirectory);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ModBase.Log(ex, $"[Terracotta] 下载联机文件失败：{url}", ModBase.LogLevel.Debug);
                }
            }

            return false;
        }
        finally
        {
            DeleteIfExists(archivePath);
            DeleteIfExists(archivePath + ".part");
        }
    }

    /// <summary>启动前只使用已校验的玩家文件，缺少文件时由界面引导下载。</summary>
    internal static void EnsureInstalled()
    {
        if (!IsInstalled()) throw new FileNotFoundException("请先下载陶瓦联机组件。");
    }

    private static string? FindFile(string directory, string fileName) =>
        Directory.EnumerateFiles(directory, fileName, SearchOption.AllDirectories).FirstOrDefault();

    private static void InstallFile(string sourcePath, string targetPath)
    {
        var temporaryPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(sourcePath, temporaryPath, true);
            File.Move(temporaryPath, targetPath, true);
        }
        finally
        {
            DeleteIfExists(temporaryPath);
        }
    }

    private static bool HashMatchesSha512(string path, string expected)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            return string.Equals(Convert.ToHexString(SHA512.HashData(stream)), expected,
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时文件清理失败不影响已完成的下载。
        }
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响已安装的文件。
        }
    }

    private static bool HashMatches(string path, string expected)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expected,
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     启动陶瓦联机并返回本地端口。
    ///     官方在 --hmcl 模式下会把真正的服务进程分离出去，自己只负责写端口文件后退出，
    ///     因此这里不依赖进程句柄存活，连关停也走 HTTP 接口。
    /// </summary>
    internal static async Task<int> StartAsync(CancellationToken cancellationToken = default)
    {
        lock (Sync)
        {
            if (IsRunning) return Port;
        }

        EnsureInstalled();

        var portFile = Path.Combine(InstallDirectory, "port.json");
        try
        {
            if (File.Exists(portFile)) File.Delete(portFile);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Terracotta] 清理旧的端口文件失败", ModBase.LogLevel.Debug);
        }

        var info = new ProcessStartInfo(ExePath, $"--hmcl \"{portFile}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = InstallDirectory
        };
        using var process = Process.Start(info)
                            ?? throw new InvalidOperationException("无法启动陶瓦联机进程。");

        // 父进程写完端口文件就会退出，最多等 40 秒
        var deadline = Environment.TickCount64 + 40_000;
        while (Environment.TickCount64 < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (File.Exists(portFile))
            {
                string? text = null;
                try
                {
                    using var stream = new FileStream(portFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream);
                    text = await reader.ReadToEndAsync(cancellationToken);
                }
                catch (IOException)
                {
                    // 文件正在被写入，下一轮再读
                }

                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (int.TryParse(JsonNode.Parse(text)?["port"]?.ToString(), out var port) && port > 0)
                    {
                        lock (Sync) Port = port;
                        ModBase.Log($"[Terracotta] 联机服务已就绪，端口 {port}", ModBase.LogLevel.Normal);
                        return port;
                    }
                }
            }

            await Task.Delay(300, cancellationToken);
        }

        throw new TimeoutException("陶瓦联机在 40 秒内没有就绪，请查看它的日志或重试。");
    }

    /// <summary>通过官方 HTTP 接口请求陶瓦退出。</summary>
    internal static async Task StopAsync()
    {
        int port;
        lock (Sync) port = Port;
        if (port <= 0) return;

        try
        {
            await Http.GetAsync($"http://127.0.0.1:{port}/panic?peaceful=true");
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Terracotta] 请求联机服务退出失败", ModBase.LogLevel.Debug);
        }
        finally
        {
            lock (Sync) Port = 0;
            ModBase.Log("[Terracotta] 联机服务已停止", ModBase.LogLevel.Normal);
        }
    }

    /// <summary>
    ///     读取陶瓦的当前状态（waiting / host-scanning / host-ok / guest-ok / exception 等）。
    ///     服务未运行或请求失败时返回 null。
    /// </summary>
    internal static async Task<JsonObject?> GetStateAsync()
    {
        int port;
        lock (Sync) port = Port;
        if (port <= 0) return null;

        try
        {
            var text = await Http.GetStringAsync($"http://127.0.0.1:{port}/state/");
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Terracotta] 读取联机状态失败", ModBase.LogLevel.Debug);
            return null;
        }
    }

    /// <summary>
    ///     开始当房主：陶瓦会扫描本机的局域网世界，发现后自动建立房间。
    ///     room 为空时由陶瓦随机生成房间码。
    /// </summary>
    internal static async Task<bool> HostAsync(string? room, string? player)
    {
        int port;
        lock (Sync) port = Port;
        if (port <= 0) return false;

        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(room)) query.Add("room=" + Uri.EscapeDataString(room.Trim()));
        if (!string.IsNullOrWhiteSpace(player)) query.Add("player=" + Uri.EscapeDataString(player.Trim()));

        var url = $"http://127.0.0.1:{port}/state/scanning" +
                  (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        try
        {
            using var response = await Http.GetAsync(url);
            ModBase.Log($"[Terracotta] 请求开房，返回 {(int)response.StatusCode}", ModBase.LogLevel.Normal);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Terracotta] 请求开房失败", ModBase.LogLevel.Hint);
            return false;
        }
    }

    /// <summary>加入一个房间。</summary>
    internal static async Task<bool> JoinAsync(string room, string? player)
    {
        int port;
        lock (Sync) port = Port;
        if (port <= 0 || string.IsNullOrWhiteSpace(room)) return false;

        var query = new List<string> { "room=" + Uri.EscapeDataString(room.Trim()) };
        if (!string.IsNullOrWhiteSpace(player)) query.Add("player=" + Uri.EscapeDataString(player.Trim()));

        try
        {
            using var response = await Http.GetAsync(
                $"http://127.0.0.1:{port}/state/guesting?{string.Join("&", query)}");
            ModBase.Log($"[Terracotta] 请求加入房间 {room}，返回 {(int)response.StatusCode}",
                ModBase.LogLevel.Normal);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Terracotta] 请求加入房间失败", ModBase.LogLevel.Hint);
            return false;
        }
    }

    /// <summary>把当前状态复位到等待（取消开房 / 退出房间）。</summary>
    internal static async Task ResetAsync()
    {
        int port;
        lock (Sync) port = Port;
        if (port <= 0) return;

        try
        {
            await Http.GetAsync($"http://127.0.0.1:{port}/state/ide");
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Terracotta] 复位联机状态失败", ModBase.LogLevel.Debug);
        }
    }

    /// <summary>
    ///     启动器退出时收尾，避免留下后台服务。
    ///     注意：这里在 UI 线程上同步等待，因此不能调用 StopAsync——
    ///     那个 async 方法的续体会回到 UI 线程，而我们正阻塞着它，会死锁。
    ///     HttpClient 内部不捕获同步上下文，直接阻塞是安全的。
    /// </summary>
    internal static void Shutdown()
    {
        int port;
        lock (Sync) port = Port;
        if (port <= 0) return;

        try
        {
            Http.GetAsync($"http://127.0.0.1:{port}/panic?peaceful=true").GetAwaiter().GetResult();
            ModBase.Log("[Terracotta] 已请求联机服务随启动器退出", ModBase.LogLevel.Normal);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Terracotta] 退出时停止联机服务失败", ModBase.LogLevel.Debug);
        }
        finally
        {
            lock (Sync) Port = 0;
        }
    }
}
