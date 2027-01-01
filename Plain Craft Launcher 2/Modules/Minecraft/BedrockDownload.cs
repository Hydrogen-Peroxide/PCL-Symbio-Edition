using PCL.Network;

namespace PCL;

internal static class BedrockDownload
{
    public static DownloadFile CreatePackage(IEnumerable<string> urls, string path, string? md5)
    {
        return new DownloadFile(urls, path, new ModBase.FileChecker(minSize: 1, hash: md5 ?? string.Empty))
        {
            UseConfiguredChunkCount = true,
            VerifyAfterDownload = true
        };
    }

    public static Task DownloadArchiveAsync(string url, string path, CancellationToken token,
        Action<long, long>? onProgress = null)
        => DownloadArchiveAsync([url], path, token, onProgress);

    public static Task DownloadArchiveAsync(IEnumerable<string> urls, string path, CancellationToken token,
        Action<long, long>? onProgress = null)
    {
        var file = CreatePackage(urls, path, null);
        return FileDownloader.DownloadAsync(file.Urls, path, cancellationToken: token, trackedFile: file,
            onProgress: onProgress);
    }

    public static async Task DownloadDependencyAsync(string url, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var file = new DownloadFile([url], path, new ModBase.FileChecker(minSize: 1),
            customUserAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64)")
        {
            UseConfiguredChunkCount = true,
            VerifyAfterDownload = true,
            Referrer = new Uri("https://store.rg-adguard.net/")
        };
        await FileDownloader.DownloadAsync(file.Urls, file.LocalPath, customUserAgent: file.CustomUserAgent,
            cancellationToken: timeout.Token, trackedFile: file).ConfigureAwait(false);
    }
}
