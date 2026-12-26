using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using PCL.Core.App.Configuration;
using PCL.Core.App.IoC;
using PCL.Core.Logging;
using PCL.Core.Utils;
using PCL.Core.Utils.OS;
using Sentry;

namespace PCL.Core.App.Essentials;

/// <summary>
/// PCLSE 自己的匿名遥测入口。只接收主动上报的结构化事件，不自动转发日志正文。
/// </summary>
// Loading 阶段先启动同步服务，再等待异步配置服务；跨阶段才能保证配置已就绪。
[LifecycleService(LifecycleState.Loaded, Priority = 100)]
public sealed partial class TelemetryService : GeneralService
{
    // DSN 是客户端公开标识，认证令牌不会进入源码。

    private const string QueueFileName = "pclse-telemetry-v1.jsonl";
    private const int MaxQueuedEvents = 200;
    private const int MaxExceptionDepth = 8;
    private const int MaxStackFrames = 12;
    private const long PerformanceTelemetryIntervalMs = 60_000;
    private static readonly object FileSync = new();
    private static long lastPerformanceTelemetryMs;
    private static volatile TelemetryService? instance;

    private readonly LifecycleContext context;

    private TelemetryService() : base("pclse-telemetry", "PCLSE 遥测", false)
    {
        context = ServiceContext;
    }

    [RegisterConfigEvent]
    public static ConfigEventRegistry OnTelemetryConfigChanged => new(
        [Config.System.TelemetryCrashesConfig, Config.System.TelemetryUsageConfig],
        trigger: ConfigEvent.Update,
        handler: _ => Refresh()
    );

    /// <summary>是否配置了 PCLSE 自己的接收端。CE 的 SENTRY_DSN 永远不会被使用。</summary>
    public static bool IsConfigured => !string.IsNullOrWhiteSpace(Secrets.TelemetryDsn);

    public static string LocalQueuePath => Path.Combine(Paths.SharedLocalData, QueueFileName);

    /// <summary>
    /// 设置变化后重新创建 SDK，确保关闭开关后本地进程不会再保留已开启的上报通道。
    /// </summary>
    public static void Refresh()
    {
        instance?.RefreshSdk();
    }

    public static void ClearLocalData()
    {
        try
        {
            if (File.Exists(LocalQueuePath)) File.Delete(LocalQueuePath);
        }
        catch (Exception ex)
        {
            LogWrapper.Warn("PCLSE Telemetry", $"Failed to clear local queue: {ex.GetType().Name}");
        }
    }

    public static void RecordSessionStarted(string shell)
    {
        if (instance is not { } service || !Config.System.TelemetryUsage) return;
        service.Enqueue("pclse.session.started", "session", new()
        {
            ["shell"] = shell == "legacy" ? "legacy" : "modern"
        });
    }

    public static void RecordPerformance(double fps, double averageFrameMs, double maxFrameMs, int longFrames)
    {
        if (instance is not { } service || !Config.System.TelemetryUsage || !TryBeginPerformanceTelemetry()) return;
        RecordPerformanceTransaction(fps, averageFrameMs, maxFrameMs, longFrames);
        service.Enqueue("pclse.performance.summary", "performance", new()
        {
            ["fps_bucket"] = Bucket(fps, [20, 30, 40, 50, 60]),
            ["average_ms_bucket"] = Bucket(averageFrameMs, [16, 25, 33, 50]),
            ["max_ms_bucket"] = Bucket(maxFrameMs, [33, 50, 100, 250]),
            ["long_frames_bucket"] = Bucket(longFrames, [1, 3, 10, 30])
        });
    }

    public static void RecordLaunchFinished(string edition, string loader, bool success, double? durationSeconds)
    {
        if (instance is not { } service || !Config.System.TelemetryUsage) return;
        service.Enqueue("pclse.game.launch_finished", "launch", new()
        {
            ["edition"] = Normalize(edition, ["java", "bedrock"]),
            ["loader"] = Normalize(loader, ["vanilla", "forge", "neoforge", "fabric", "quilt", "other"]),
            ["result"] = success ? "success" : "failure",
            ["duration_bucket"] = durationSeconds is { } seconds
                ? Bucket(seconds, [3, 5, 10, 20, 40, 90])
                : "unknown"
        });
    }

    public static void RecordError(Exception exception, string source, string? operation = null)
    {
        if (instance is not { } service || exception is ThreadInterruptedException) return;
        try
        {
            if (Config.System.TelemetryCrashes) service.CaptureException(exception, source, operation);
        }
        catch
        {
            // 遥测不能参与错误处理链，否则会把可恢复的界面错误变成致命错误。
        }
    }

    public override void Start()
    {
        // 启动早期的错误也会进入 RecordError，配置未就绪时不能触碰任何配置组。
        if (!ConfigService.IsInitialized) return;
        RefreshSdk();
        instance = this;
    }

    private void RefreshSdk()
    {
        if (!IsConfigured)
        {
            context.Debug("未配置 PCLSE 独立遥测接收地址，已禁用遥测");
            return;
        }

        SentrySdk.Close();
        if (!Config.System.TelemetryCrashes && !Config.System.TelemetryUsage)
        {
            context.Debug("用户未授权任何 PCLSE 遥测类型，已停用 SDK");
            return;
        }

        var initialized = false;
        SentrySdk.Init(options =>
        {
            options.Dsn = Secrets.TelemetryDsn;
            options.Release = $"pclse@{Basics.VersionName}+{Basics.VersionCode}";
            options.Environment = Config.Update.UpdateChannel.ToString().ToLowerInvariant();
            options.SendDefaultPii = false;
            options.AutoSessionTracking = false;
#pragma warning disable SENTRY0001 // 这里明确关闭了用户身份与 IP，避免桌面端携带机器标识。
            options.ConfigureDataCollection(collection =>
            {
                collection.UserInfo = false;
                collection.Cookies = KeyValueCollectionBehavior.Off;
                collection.UrlQueryParams = KeyValueCollectionBehavior.Off;
            });
#pragma warning restore SENTRY0001
            options.IsGlobalModeEnabled = true;
            options.DisableWinUiUnhandledExceptionIntegration();
            options.DisableAppDomainProcessExitFlush();
            options.TracesSampleRate = Config.System.TelemetryUsage ? TraceSampleRate : null;
            options.SetBeforeSend(RedactSentryEvent);
            options.SetBeforeSendTransaction(RedactSentryTransaction);
            options.SetBeforeSendLog(RedactSentryLog);
            initialized = true;
        });
        if (initialized) context.Info("PCLSE 遥测已初始化");
        else context.Warn("PCLSE 遥测 SDK 初始化失败，未启用上报");
    }

    public override void Stop()
    {
        instance = null;
        if (IsConfigured)
        {
            SentrySdk.FlushAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            SentrySdk.Close();
        }
    }

    private void CaptureException(Exception exception, string source, string? operation)
    {
        if (!IsConfigured) return;
        var normalized = NormalizeException(exception);
        var sentryEvent = new SentryEvent(exception)
        {
            Level = SentryLevel.Error,
            Message = new SentryMessage { Formatted = source },
            Fingerprint = ["pclse", normalized.Type, normalized.TopFrame ?? normalized.Module ?? "unknown"]
        };
        sentryEvent.SetTag("event", "pclse.error.recorded");
        sentryEvent.SetTag("source", Normalize(source, ["ui", "startup", "launch", "download", "unknown"]));
        sentryEvent.SetTag("shell", Config.Preference.UseLegacyShell ? "legacy" : "modern");
        SentrySdk.CaptureEvent(sentryEvent, scope =>
        {
            scope.SetExtra("page", operation is null ? "unknown" : SanitizeOperation(operation));
            scope.SetExtra("exception_fingerprint", normalized.Fingerprint);
        });
    }

    private void Enqueue(string eventName, string source, Dictionary<string, string> properties)
    {
        if (!IsConfigured || !IsEventAllowed(eventName, Config.System.TelemetryCrashes, Config.System.TelemetryUsage)) return;
        try
        {
            var envelope = new TelemetryEnvelope
            {
                SchemaVersion = 1,
                Event = eventName,
                OccurredAt = DateTimeOffset.UtcNow,
                SessionId = SessionId,
                Release = $"pclse@{Basics.VersionName}+{Basics.VersionCode}",
                Environment = Config.Update.UpdateChannel.ToString().ToLowerInvariant(),
                OsBuild = Environment.OSVersion.Version.Build,
                Architecture = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.Arm64 => "arm64",
                    Architecture.X64 => "x64",
                    _ => "other"
                },
                MemoryBucket = MemoryBucket(),
                Properties = properties
            };
            lock (FileSync)
            {
                var json = JsonSerializer.Serialize(envelope, JsonCompat.SerializerOptions);
                var path = LocalQueuePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var lines = File.Exists(path) ? File.ReadLines(path).ToList() : [];
                lines.Add(json);
                if (lines.Count > MaxQueuedEvents) lines.RemoveRange(0, lines.Count - MaxQueuedEvents);
                File.WriteAllLines(path, lines);
            }
            EnqueueToSentry(envelope, source);
        }
        catch (Exception ex)
        {
            context.Debug("PCLSE 遥测事件写入失败", ex);
        }
    }

    private static void EnqueueToSentry(TelemetryEnvelope envelope, string source)
    {
        var sentryEvent = new SentryEvent
        {
            Level = SentryLevel.Info,
            Message = new SentryMessage { Formatted = envelope.Event },
            Fingerprint = ["pclse", envelope.Event]
        };
        sentryEvent.SetTag("event", envelope.Event);
        sentryEvent.SetTag("source", source);
        sentryEvent.SetTag("shell", Config.Preference.UseLegacyShell ? "legacy" : "modern");
        SentrySdk.CaptureEvent(sentryEvent, scope =>
        {
            scope.SetExtra("schema_version", envelope.SchemaVersion);
            scope.SetExtra("session_id", envelope.SessionId);
            scope.SetExtra("os_build", envelope.OsBuild);
            scope.SetExtra("architecture", envelope.Architecture);
            scope.SetExtra("memory_bucket", envelope.MemoryBucket);
            foreach (var (key, value) in envelope.Properties) scope.SetExtra(key, value);
        });
    }

    private static void RecordPerformanceTransaction(double fps, double averageFrameMs, double maxFrameMs, int longFrames)
    {
        if (!IsConfigured || !SentrySdk.IsEnabled) return;
        try
        {
            var transaction = SentrySdk.StartTransaction("pclse.performance.summary", "telemetry.performance");
            // SDK 只从当前 Scope 获取待提交 transaction，局部创建的实例不会被自动收集。
            SentrySdk.ConfigureScope(scope => scope.Transaction = transaction);
            transaction.SetData("fps_bucket", Bucket(fps, [20, 30, 40, 50, 60]));
            transaction.SetData("average_ms_bucket", Bucket(averageFrameMs, [16, 25, 33, 50]));
            transaction.SetData("max_ms_bucket", Bucket(maxFrameMs, [33, 50, 100, 250]));
            transaction.SetData("long_frames_bucket", Bucket(longFrames, [1, 3, 10, 30]));
            SentrySdk.Logger.LogInfo(log =>
            {
                log.SetAttribute("event", "pclse.performance.summary");
                log.SetAttribute("fps_bucket", Bucket(fps, [20, 30, 40, 50, 60]));
            }, "PCLSE performance sample");
            transaction.Finish();
        }
        catch (Exception ex)
        {
            instance?.context.Debug("PCLSE 性能追踪记录失败", ex);
        }
    }

    internal static bool IsEventAllowed(string? name, bool crashes, bool usage) => name switch
    {
        "pclse.error.recorded" => crashes,
        "pclse.session.started" or "pclse.performance.summary" or "pclse.game.launch_finished" => usage,
        _ => false
    };

    private static SentryTransaction? RedactSentryTransaction(SentryTransaction transaction, SentryHint _) =>
        Config.System.TelemetryUsage ? transaction : null;

    private static SentryLog? RedactSentryLog(SentryLog log) => Config.System.TelemetryUsage ? log : null;

    private static SentryEvent? RedactSentryEvent(SentryEvent @event, SentryHint? _)
    {
        // SDK 自动捕获的异常也会经过这里，不能把同意使用统计当成同意发送崩溃诊断。
        if (!@event.Tags.TryGetValue("event", out var name) ||
            !IsEventAllowed(name, Config.System.TelemetryCrashes, Config.System.TelemetryUsage)) return null;
#pragma warning disable CS8625 // Sentry 用 null 表示清空默认身份字段。
        @event.ServerName = null;
        @event.User = null;
        @event.Request = null;
        @event.Contexts.Device.Timezone = null;
        @event.Contexts.OperatingSystem.Name = null;
        @event.Contexts.OperatingSystem.RawDescription = null;
        @event.Contexts.OperatingSystem.Version = null;
        @event.Contexts.OperatingSystem.Build = null;
#pragma warning restore CS8625
        @event.Contexts.Remove("Current Culture");
        @event.Contexts.Remove("Dynamic Code");
        @event.Contexts.Remove("Memory Info");
        @event.Contexts.Remove("ThreadPool Info");
        @event.Contexts.Device.BootTime = null;
        @event.SentryThreads = null;
        @event.Contexts.Runtime.Version = null;
        @event.Contexts.Runtime.RawDescription = null;
        @event.Contexts.Runtime.Identifier = null;
        @event.Contexts.Device.Architecture = Config.System.TelemetryUsage ? RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant() : null;
        if (@event.Message is { Formatted: { } formatted }) @event.Message.Formatted = SanitizeText(formatted);
        if (@event.Exception is { } exception)
        {
            @event.SentryExceptions = null;
            @event.SetExtra("exception_fingerprint", NormalizeException(exception).Fingerprint);
        }
        return @event;
    }

    [GeneratedRegex("(?i)(?:[a-z]:\\\\|/home/|/users/)[^\\s\\\"']+")]
    private static partial Regex AbsolutePathRegex();

    [GeneratedRegex("(?i)(?:access_token|refresh_token|client_secret|authorization|device_code|xuid|uuid|sessionid|serverip)\\s*[=:]\\s*[^\\s,;]+")]
    private static partial Regex SecretRegex();

    private static string SanitizeText(string text)
    {
        text = SecretRegex().Replace(text, "$1=[redacted]");
        text = AbsolutePathRegex().Replace(text, "[path]");
        return text.Length <= 1000 ? text : text[..1000] + "…";
    }

    private static string SanitizeOperation(string operation)
    {
        var sanitized = SanitizeText(operation);
        return sanitized.Length <= 100 ? sanitized : sanitized[..100];
    }

    private static NormalizedException NormalizeException(Exception exception)
    {
        var chain = new List<string>();
        for (var ex = exception; ex is not null && chain.Count < MaxExceptionDepth; ex = ex.InnerException)
            chain.Add(ex.GetType().FullName ?? ex.GetType().Name);

        var frames = new StackTrace(exception, true).GetFrames()
            .Select(frame => frame.GetMethod())
            .Where(method => method is not null)
            .Select(method => $"{method!.DeclaringType?.FullName ?? "unknown"}.{method.Name}")
            .Where(frame => frame.Contains("PCL", StringComparison.Ordinal))
            .Take(MaxStackFrames)
            .ToList();
        var topFrame = frames.FirstOrDefault();
        var module = topFrame?.Split('.', 3).FirstOrDefault();
        var fingerprint = $"{chain.FirstOrDefault() ?? "Exception"}|{module ?? "unknown"}|{topFrame ?? "unknown"}";
        return new NormalizedException(chain.FirstOrDefault() ?? "Exception", topFrame, module, fingerprint, frames);
    }

    private static string Bucket(double value, IReadOnlyList<double> thresholds)
    {
        foreach (var threshold in thresholds)
            if (value <= threshold) return threshold.ToString("0.##", CultureInfo.InvariantCulture);
        return $">{thresholds[^1].ToString("0.##", CultureInfo.InvariantCulture)}";
    }

    private static string Normalize(string value, IReadOnlyCollection<string> allowed)
    {
        var normalized = value.Trim().ToLowerInvariant();
        return allowed.Contains(normalized) ? normalized : "other";
    }

    private static string MemoryBucket()
    {
        var bytes = KernelInterop.GetPhysicalMemoryBytes().Total;
        var gb = bytes / 1024d / 1024d / 1024d;
        return gb <= 8 ? "8gb_or_less" : gb <= 16 ? "9_16gb" : gb <= 32 ? "17_32gb" : "over_32gb";
    }

    private static bool TryBeginPerformanceTelemetry()
    {
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref lastPerformanceTelemetryMs);
        if (last != 0 && now - last < PerformanceTelemetryIntervalMs) return false;
        return Interlocked.CompareExchange(ref lastPerformanceTelemetryMs, now, last) == last;
    }

    private static double TraceSampleRate
    {
        get
        {
#if DEBUG
            if (double.TryParse(Environment.GetEnvironmentVariable("PCLSE_TELEMETRY_TRACE_RATE"),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var sampleRate)
                && sampleRate is > 0 and <= 1)
                return sampleRate;
#endif
            return 0.05;
        }
    }

    private static readonly string SessionId = GetSessionId();

    private static string GetSessionId() =>
        Environment.GetEnvironmentVariable("PCLSE_TELEMETRY_SESSION_ID") is { Length: > 0 } session
            ? session
            : Guid.NewGuid().ToString("N");

    private sealed class TelemetryEnvelope
    {
        public int SchemaVersion { get; init; }
        public required string Event { get; init; }
        public DateTimeOffset OccurredAt { get; init; }
        public required string SessionId { get; init; }
        public required string Release { get; init; }
        public required string Environment { get; init; }
        public int OsBuild { get; init; }
        public required string Architecture { get; init; }
        public required string MemoryBucket { get; init; }
        public required Dictionary<string, string> Properties { get; init; }
    }

    private sealed record NormalizedException(
        string Type,
        string? TopFrame,
        string? Module,
        string Fingerprint,
        IReadOnlyList<string> Frames);
}
