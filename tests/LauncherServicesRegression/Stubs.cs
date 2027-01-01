using System.Diagnostics.CodeAnalysis;

namespace PCL
{
    // This fixture exercises process lifetimes; a real Xbox session must never be started by the host.
    public static class BLoaderXUserBridge
    {
        public sealed record Session;
        public static void BeginForSuspendedProcess(int processId, Session session) =>
            throw new NotSupportedException("Xbox sessions are outside this fixture.");
    }

    public static partial class ModBase
    {
        public const string versionBaseName = "1.0.0";
        public const int versionCode = 10000;
        public enum LogLevel { Debug, Normal, Hint, Developer }
        public static void Log(string message, LogLevel level = LogLevel.Normal, string? userSummary = null) { }
        public static void Log(Exception error, string message, LogLevel level = LogLevel.Normal, string? userSummary = null) { }
    }
    public static class ModLoader
    {
        public class LoaderBase;
        public sealed class LoaderTask<TInput, TOutput>(string name, Action<LoaderTask<TInput, TOutput>> action) : LoaderBase
        {
            public TOutput output = default!;
            public void Run() => action(this);
        }
    }
}

namespace PCL.Network
{
    public sealed class RequestParam
    {
        public int Retries;
        public int Timeout;
        public bool UseBrowserUserAgent;
        public string? Accept;
        public Dictionary<string, string>? Headers;
    }
    public static class Requester
    {
        public static string FetchString(string url, RequestParam options) => throw new InvalidOperationException("Real network is forbidden in this regression host.");
    }
    public sealed class DownloadFile(string[] urls, string output) { public string[] Urls { get; } = urls; }
}
namespace PCL.Network.Loaders
{
    public sealed class LoaderDownload(string name, List<PCL.Network.DownloadFile> files) : PCL.ModLoader.LoaderBase;
}
namespace PCL.Core.App
{
    // UpdatesCnbModel 只读取该令牌以决定是否附加鉴权头，测试中默认无令牌。
    public static class Secrets
    {
        public static string CnbToken { get; set; } = "";
    }
}
namespace PCL.Core.App.IoC
{
    // FileConfigStorage 仅依赖 HasShutdownStarted，测试宿主无需引入完整生命周期实现。
    public static class Lifecycle { public static bool HasShutdownStarted => false; }
}
namespace PCL.Core.App.Localization
{
    public static class Lang { public static string Text(string key, params object[] args) => key; }
}
namespace PCL.Core.Logging
{
    public static class LogWrapper
    {
        public static void Trace(string category, string message) { }
        public static void Error(Exception error, string category, string message) { }
        public static void Warn(Exception error, string category, string message) { }
        public static void Warn(string category, string message) { }
    }
}
namespace PCL.Core.UI
{
    public enum MsgBoxTheme { Error }
    public static class MsgBoxWrapper
    {
        public static event Action<bool>? OnShow;
        public static void Show(string message, string title, MsgBoxTheme theme, bool block = true) => OnShow?.Invoke(block);
    }
    public static class ExceptionDetails { public static string Compose(string summary, Exception error) => summary; }
}
namespace PCL.Core.App.Configuration.Storage
{
    public enum StorageAction { Get, Exists, Set, Delete }
    // Only lifecycle/access plumbing is stubbed; the channel, worker and timer are actual launcher source.
    public abstract class ConfigStorage
    {
        protected abstract bool OnAccess<TKey, TValue>(StorageAction action, ref TKey key,
            [NotNullWhen(true)] ref TValue value, object? argument);
        protected virtual void OnStop() { }
        public void Stop() => OnStop();
        public void SetValue<T>(string key, T value) => OnAccess(StorageAction.Set, ref key, ref value, null);
        public void Delete(string key) { object? value = null; OnAccess(StorageAction.Delete, ref key, ref value, null); }
    }
}
