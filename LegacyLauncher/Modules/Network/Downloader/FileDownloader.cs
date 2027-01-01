using System.IO;
using System.Net.Http;
using Downloader;
using PCL.Core.IO.Net;


namespace PCL.Network;

public static class FileDownloader
{
    // Downloader 会把扩展名转为小写，区分大小写的文件系统上必须用同一名称清理和收尾。
    private static readonly string TemporaryExtension = ModNet.netDownloadEnd.ToLowerInvariant();

    public static async Task DownloadAsync(string url, string localPath, bool useBrowserUserAgent = false,
        string customUserAgent = "", CancellationToken cancellationToken = default,
        bool enableParallelChunks = true, DownloadFile? trackedFile = null,
        Action<long, long>? onProgress = null)
    {
        await DownloadAsync([url], localPath, useBrowserUserAgent, customUserAgent, cancellationToken,
            enableParallelChunks, trackedFile, onProgress).ConfigureAwait(false);
    }

    public static async Task DownloadAsync(IEnumerable<string> urls, string localPath, bool useBrowserUserAgent = false,
        string customUserAgent = "", CancellationToken cancellationToken = default,
        bool enableParallelChunks = true, DownloadFile? trackedFile = null,
        Action<long, long>? onProgress = null)
    {
        using var lease = await DownloadPathLock.AcquireAsync(localPath, cancellationToken).ConfigureAwait(false);
        await DownloadCoreAsync(urls, localPath, useBrowserUserAgent, customUserAgent, cancellationToken,
            enableParallelChunks, trackedFile, onProgress).ConfigureAwait(false);
    }

    public static void DownloadByLoader(string url, string localPath, bool useBrowserUserAgent = false,
        string customUserAgent = "")
    {
        DownloadAsync(url, localPath, useBrowserUserAgent, customUserAgent).GetAwaiter().GetResult();
    }

    public static void DownloadByLoader(IEnumerable<string> urls, string localPath, bool useBrowserUserAgent = false,
        string customUserAgent = "")
    {
        DownloadAsync(urls, localPath, useBrowserUserAgent, customUserAgent).GetAwaiter().GetResult();
    }

    internal static async Task DownloadForLoaderAsync(DownloadFile file, CancellationToken token,
        bool enableParallelChunks, bool willRetry = false)
    {
        var path = file.LocalPath;
        // 两个加载器可能共享同一文件对象，排队和取消等待都不能改写当前下载的进度。
        using var lease = await DownloadPathLock.AcquireAsync(path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        try
        {
            // 前一个任务可能已写入可复用文件，校验通过时保留已完成的进度。
            file.IsCopy = file.Check is { canUseExistsFile: true } checker && checker.Check(path) is null;
            token.ThrowIfCancellationRequested();
            if (!file.IsCopy)
            {
                file.State = NetState.Connecting;
                await DownloadCoreAsync(file.Urls, path, file.UseBrowserUserAgent, file.CustomUserAgent,
                    token, enableParallelChunks, file, null).ConfigureAwait(false);
            }

            try
            {
                file.TotalSize = new FileInfo(path).Length;
            }
            catch (IOException)
            {
                file.TotalSize = -1;
            }
            file.IsUnknownSize = file.TotalSize < 0;
            file.DownloadedBytes = Math.Max(0, file.TotalSize);
            file.State = NetState.Finished;
        }
        catch (Exception ex)
        {
            file.State = willRetry && ex is not OperationCanceledException
                ? NetState.WaitingToDownload : NetState.Interrupted;
            throw;
        }
        finally
        {
            file.Speed = 0;
            file.ActiveThreads = 0;
        }
    }

    private static async Task DownloadCoreAsync(IEnumerable<string> urls, string localPath, bool useBrowserUserAgent,
        string customUserAgent, CancellationToken cancellationToken, bool enableParallelChunks,
        DownloadFile? trackedFile, Action<long, long>? onProgress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var urlList = urls.Select(url => RequestSigning.SecretCdnSign(url.Trim())).Where(url => !string.IsNullOrWhiteSpace(url))
            .Distinct().ToList();
        if (urlList.Count == 0)
            throw new ArgumentException("未提供可用的下载地址", nameof(urls));

        var directory = Path.GetDirectoryName(localPath) ?? throw new ArgumentException("下载路径无效", nameof(localPath));
        Directory.CreateDirectory(directory);

        Exception? lastException = null;
        foreach (var url in urlList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 另一任务的目标可能正好以 .PCLDownloading 结尾。每次尝试只写入和清理自己的临时文件。
            var staging = Path.Combine(directory, $".pcl-{Guid.NewGuid():N}.tmp");
            try
            {
                ModBase.Log($"[Download] 开始下载：{url} -> {localPath}");
                await DownloadSingleAsync(url, staging, useBrowserUserAgent, customUserAgent, cancellationToken,
                    enableParallelChunks, trackedFile, onProgress).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staging, localPath, overwrite: true);
                ModBase.Log($"[Download] 下载成功：{localPath}");
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                ModBase.Log(ex, $"[Download] 下载失败，尝试下一个源：{url}", ModBase.LogLevel.Debug);
            }
            finally
            {
                CleanupTempFiles(staging);
            }
        }

        throw new IOException($"下载失败：{localPath}", lastException);
    }

    private static async Task DownloadSingleAsync(string url, string localPath, bool useBrowserUserAgent,
        string customUserAgent, CancellationToken cancellationToken, bool enableParallelChunks,
        DownloadFile? trackedFile, Action<long, long>? onProgress)
    {
        var perFileThreadLimit = enableParallelChunks ? Math.Max(1, ModNet.NetTaskThreadLimit) : 1;
        var useConfiguredChunks = trackedFile?.UseConfiguredChunkCount == true;
        // 安装包可独占一个下载任务，小文件仍需限制分块，避免过多短连接。
        var chunkCount = Math.Min(perFileThreadLimit, useConfiguredChunks ? 256 : 4);
        using var client = GetHttpClient(url);
        if (trackedFile?.Referrer is { } referrer)
            client.DefaultRequestHeaders.Referrer = referrer;
        if (!string.IsNullOrWhiteSpace(customUserAgent))
        {
            client.DefaultRequestHeaders.UserAgent.Clear();
            client.DefaultRequestHeaders.UserAgent.ParseAdd(customUserAgent);
        }
        var configuration = new DownloadConfiguration
        {
            ChunkCount = chunkCount,
            ParallelCount = chunkCount,
            ParallelDownload = chunkCount > 1,
            MaximumBytesPerSecond = ModNet.NetTaskSpeedLimitHigh > 0 ? ModNet.NetTaskSpeedLimitHigh : 0,
            MaxTryAgainOnFailure = 2,
            BlockTimeout = 60000,
            DownloadFileExtension = TemporaryExtension,
            EnableAutoResumeDownload = false,
            CustomHttpClientFactory = () => client,
            MinimumChunkSize = useConfiguredChunks ? 1024 * 1024L : 0,
            MinimumSizeOfChunking = 1024 * 1024L,
            MaximumMemoryBufferBytes = 256L * 1024 * 1024,
        };

        using var downloader = new DownloadService(configuration);
        using var cancelReg = cancellationToken.Register(() =>
        {
            try { downloader.CancelAsync(); } catch {  } // 忽略
        });
        var tcs = new TaskCompletionSource<bool>();
        void UpdateDownloadStat(DownloadProgressChangedEventArgs args)
        {
            // 进度回调与 trackedFile 无关：调用方可能只想显示进度而不需要 DownloadFile 统计
            try { onProgress?.Invoke(args.ReceivedBytesSize, args.TotalBytesToReceive); }
            catch { /* 进度回调异常不影响下载 */ }
            if (trackedFile is null)
                return;

            trackedFile.State = PCL.Network.NetState.Downloading;
            trackedFile.TotalSize = Math.Max(trackedFile.TotalSize, args.TotalBytesToReceive);
            trackedFile.IsUnknownSize = trackedFile.TotalSize <= 0;
            trackedFile.DownloadedBytes = Math.Max(trackedFile.DownloadedBytes, args.ReceivedBytesSize);
            trackedFile.Speed = Math.Max(0L, (long)Math.Round(args.BytesPerSecondSpeed));
            trackedFile.ActiveThreads = Math.Max(0, args.ActiveChunks);
        }

        downloader.DownloadStarted += (_, args) =>
        {
            if (trackedFile is null)
                return;

            trackedFile.State = PCL.Network.NetState.Reading;
            trackedFile.TotalSize = args.TotalBytesToReceive;
            trackedFile.IsUnknownSize = args.TotalBytesToReceive <= 0;
            trackedFile.DownloadedBytes = 0;
            trackedFile.Speed = 0;
            trackedFile.ActiveThreads = 0;
        };
        downloader.DownloadProgressChanged += (_, args) => UpdateDownloadStat(args);
        downloader.DownloadFileCompleted += (_, args) =>
        {
            if (trackedFile is not null)
            {
                trackedFile.Speed = 0;
                trackedFile.ActiveThreads = 0;
                if (!args.Cancelled && args.Error is null)
                    trackedFile.DownloadedBytes = Math.Max(trackedFile.DownloadedBytes, trackedFile.TotalSize);
            }

            if (args.Cancelled)
                tcs.TrySetCanceled();
            else if (args.Error != null)
                tcs.TrySetException(args.Error);
            else
                tcs.TrySetResult(true);
        };
        try
        {
            await downloader.DownloadFileTaskAsync(url, localPath, cancellationToken).ConfigureAwait(false);
            await tcs.Task.ConfigureAwait(false);
            var tempPath = localPath + TemporaryExtension;
            if (!File.Exists(localPath) && File.Exists(tempPath))
            {
                for (var retry = 0; retry < 5; retry++)
                {
                    try
                    {
                        File.Move(tempPath, localPath, true);
                        break;
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(100);
                    }
                }
            }
            if (!File.Exists(localPath))
                throw new IOException($"下载未产生任何文件：{localPath}");
            cancellationToken.ThrowIfCancellationRequested();
            if (trackedFile?.VerifyAfterDownload == true && trackedFile.Check?.Check(localPath) is { } error)
                throw new IOException(error);
        }
        catch (TaskCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (TaskCanceledException ex)
        {
            throw new TimeoutException($"下载超时（{url}）", ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new IOException($"下载失败：{url}", ex);
        }
    }

    private static void CleanupTempFiles(string localPath)
    {
        var tempPath = localPath + TemporaryExtension;
        TryDeleteFile(localPath);
        TryDeleteFile(tempPath);
    }

    private static void TryDeleteFile(string path)
    {
        for (var retry = 0; retry < 5; retry++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static HttpClient GetHttpClient(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var parsedUri)
            && parsedUri.Host is "edge.forgecdn.net" or "mediafilez.forgecdn.net" or "forgecdn.net" or "api.curseforge.com")
        {
            return NetworkService.GetClient(NetworkService.CurseForgeApi);
        }
        
        return NetworkService.GetClient();
    }
}
