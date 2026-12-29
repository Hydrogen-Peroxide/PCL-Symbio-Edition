using System.Net;
using System.Text.Json.Nodes;

namespace PCL
{
    internal sealed record BedrockLocalInstance(string Id, string? Version, bool IsGdk, string Directory,
        string? Name = null, string Channel = "release");

    internal static class BedrockLibraryScanner
    {
        internal static string Resolve(string root) => Path.Combine(root, "versions");
        internal static BedrockLocalInstance? Find(string versions, string id) => null;
        internal static string ChannelFromName(string id) => throw new NotSupportedException();
        internal static IEnumerable<BedrockLocalInstance> Enumerate(string versions) => throw new NotSupportedException();
    }

    internal static class ModBedrockUwp
    {
        internal static string GetVersionDirectory(string versions, string id) =>
            Path.Combine(versions, id);
    }

    internal static class ModDownload
    {
        internal static JsonObject? cachedBedrockRawData => null;
        internal static JsonObject? LoadBedrockDataCache() => throw new NotSupportedException();
        internal static int CompareBedrockVersions(string left, string right) => throw new NotSupportedException();
    }

    internal static class ModBedrockLoader
    {
        internal const string LeviLamina = "levilamina";
        internal static string GetLoader(string instanceId) => throw new NotSupportedException();
    }

    internal enum HintType { Error, Success }

    internal static class HintService
    {
        internal static void Hint(string text, HintType severity) => throw new NotSupportedException();
    }

    internal static class ModBedrockLipRegistry
    {
        internal sealed record LipPackage(string Id, string Name);
        internal static List<LipPackage> GetAll() => throw new NotSupportedException();
        internal static void Install(LipPackage package, string directory, string version) => throw new NotSupportedException();
    }

    internal static class BedrockDownload
    {
        internal static Task DownloadArchiveAsync(string[] urls, string file, CancellationToken token) =>
            throw new NotSupportedException();
    }
}

namespace PCL.Core.App.Localization
{
    internal static class Lang
    {
        internal static string Text(string key, params object[] args) => key;
    }
}

namespace PCL.Core.UI
{
    internal static class SystemDialogs
    {
        internal static string SelectSaveFile(string title, string name, string filter) => throw new NotSupportedException();
    }
}

namespace PCL.Core.IO.Net.Http
{
    internal sealed class HttpRequest : IDisposable
    {
        internal static HttpRequest Create(string url) => throw new NotSupportedException();
        internal HttpRequest WithHeader(string name, string value) => throw new NotSupportedException();
        internal Task<HttpRequest> SendAsync(int retryTimes, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        internal Task<string> AsStringAsync(CancellationToken token) => throw new NotSupportedException();
        internal bool IsSuccessStatusCode => throw new NotSupportedException();
        internal HttpStatusCode StatusCode => throw new NotSupportedException();
        public void Dispose() { }
    }
}
