using System.Net;
using System.Net.Http.Headers;

namespace PCL
{
    public static class ModLoader
    {
        public abstract class LoaderBase
        {
            protected readonly object lockState = new();
            public string name = "";
            public int Uuid => 1;
            public Exception? Error { get; set; }
            public ModBase.LoadState State { get; set; }
            public abstract double Progress { get; set; }
            public abstract void Start(object? input = null, bool isForceRestart = false);
            public abstract void Abort();
            protected void RaisePreviewFinish() { }
        }
    }
}

namespace PCL.Network
{
    internal static class ModNet
    {
        public static NetManager NetManager { get; } = new();
        public const string netDownloadEnd = ".PCLDownloading";
        public static int NetTaskThreadLimit = 8;
        public static long NetTaskSpeedLimitHigh => -1;
    }

    internal static class RequestSigning
    {
        public static string SecretCdnSign(string url) => url;
    }
}

namespace PCL.Core.IO.Net
{
    internal static class NetworkService
    {
        public const string CurseForgeApi = "curse";
        public static PackageServer Server = null!;
        public static HttpClient GetClient(string name = "default") => new(Server, disposeHandler: false);
    }

    internal sealed class PackageServer(byte[] data) : HttpMessageHandler
    {
        private int _active;
        public int Peak { get; private set; }
        public bool DependencyHeaders { get; private set; } = true;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var range = path == "/serial" ? null : request.Headers.Range?.Ranges.Single();
            var start = (int)(range?.From ?? 0);
            var end = (int)(range?.To ?? data.Length - 1);
            var bytes = path == "/broken" ? new byte[data.Length] : data;
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(bytes, start, end - start + 1)
            };
            response.Content.Headers.ContentLength = end - start + 1;
            if (range != null)
            {
                response.Headers.AcceptRanges.Add("bytes");
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
            }

            if (end == 0) return response;
            lock (this)
            {
                Peak = Math.Max(Peak, ++_active);
                DependencyHeaders &= request.Headers.Referrer?.Host == "store.rg-adguard.net" &&
                    request.Headers.UserAgent.ToString().StartsWith("Mozilla/5.0");
            }
            Started.TrySetResult();
            try
            {
                await Task.Delay(path == "/cancel" ? 5000 : 80, token);
                return response;
            }
            finally
            {
                lock (this) _active--;
            }
        }
    }
}
