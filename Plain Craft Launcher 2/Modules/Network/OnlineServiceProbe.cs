using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PCL.Core.App;
using PCL.Core.IO.Net;

namespace PCL;

internal static class OnlineServiceProbe
{
    private const int SampleBytes = 512 * 1024;
    private const int MinimumSampleBytes = 16 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    internal sealed record Target(string NameKey, string Client, string Metadata, bool IsUpdate = false,
        Func<string, string?>? FindSample = null);

    internal enum Status { Available, MissingKey, TimedOut, HttpError, InvalidResponse, NoSample, NetworkError }

    internal readonly record struct Result(Status Status, double? LatencyMs = null, double? BitsPerSecond = null,
        int? HttpCode = null);

    internal static IReadOnlyList<Target> Targets { get; } =
    [
        new("Tools.Online.Minecraft", NetworkService.MojangPistonMeta, "mc/game/version_manifest_v2.json"),
        new("Tools.Online.Modrinth", NetworkService.ModrinthApi, "project/sodium/version?featured=true",
            FindSample: ModrinthSample),
        new("Tools.Online.CurseForge", NetworkService.CurseForgeApi, "mods/238222/files?pageSize=5",
            FindSample: CurseForgeSample),
        new("Tools.Online.Bmcl", NetworkService.Default, "https://bmclapi2.bangbang93.com/mc/game/version_manifest.json",
            FindSample: _ => "https://bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/1.20.1-47.4.0/forge-1.20.1-47.4.0-installer.jar"),
        new("Tools.Online.Cnb", NetworkService.Default, UpdatesCnbModel.ManifestUrl(UpdateManager.CnbRepo),
            true, UpdatesCnbModel.ReadSampleUrl),
        new("Tools.Online.GitHub", NetworkService.Default,
            $"https://api.github.com/repos/{UpdateManager.GitHubOwner}/{UpdateManager.GitHubRepo}/releases/latest",
            true, UpdatesGitHubModel.ReadSampleUrl)
    ];

    internal static async Task<Result> CheckAsync(Target target, SemaphoreSlim sampleGate, CancellationToken token)
    {
        if (target.Client == NetworkService.CurseForgeApi && string.IsNullOrWhiteSpace(Secrets.CurseForgeAPIKey))
            return new(Status.MissingKey);

        double? latency = null;
        try
        {
            string? sample;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var client = NetworkService.GetClient(target.Client))
            {
                timeout.CancelAfter(RequestTimeout);
                var start = Stopwatch.GetTimestamp();
                using var response = await client.GetAsync(target.Metadata, HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var (bytes, count) = await ReadBytesAsync(stream, SampleBytes + 1, timeout.Token).ConfigureAwait(false);
                if (count > SampleBytes) return new(Status.InvalidResponse);
                using var json = JsonDocument.Parse(bytes.AsMemory(0, count));
                if (json.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                    return new(Status.InvalidResponse);
                latency = elapsed;
                if (target.FindSample is null) return new(Status.Available, latency);
                sample = target.FindSample(Encoding.UTF8.GetString(bytes, 0, count));
            }

            if (!Uri.TryCreate(sample, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
                return new(Status.NoSample, latency);

            // 并行测响应时间，下载样本依次读取，避免同一次检测里的下载抢带宽。
            await sampleGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(RequestTimeout);
                using var client = NetworkService.GetClient(NetworkService.DownloadProbe);
                return await MeasureDownloadAsync(client, address, latency, timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                sampleGate.Release();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(Status.TimedOut, latency);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { })
        {
            return new(Status.HttpError, latency, HttpCode: (int)ex.StatusCode.Value);
        }
        catch (JsonException)
        {
            return new(Status.InvalidResponse, latency);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new(Status.NetworkError, latency);
        }
    }

    internal static async Task<Result> MeasureDownloadAsync(HttpClient client, Uri address, double? latency,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Range = new RangeHeaderValue(0, SampleBytes - 1);
        var start = Stopwatch.GetTimestamp();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json")
            return new(Status.InvalidResponse, latency);

        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var (_, read) = await ReadBytesAsync(stream, SampleBytes, token).ConfigureAwait(false);
        if (read < MinimumSampleBytes) return new(Status.NoSample, latency);
        return new(Status.Available, latency, read * 8d / Stopwatch.GetElapsedTime(start).TotalSeconds);
    }

    private static async Task<(byte[] Buffer, int Count)> ReadBytesAsync(Stream stream, int limit, CancellationToken token)
    {
        var buffer = new byte[limit];
        var count = 0;
        while (count < limit)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
            if (read == 0) break;
            count += read;
        }
        return (buffer, count);
    }

    private static string? ModrinthSample(string json)
    {
        if (JsonNode.Parse(json) is not JsonArray versions) return null;
        return versions.OfType<JsonObject>().SelectMany(version =>
                (version["files"] as JsonArray)?.OfType<JsonObject>() ?? [])
            .Select(file => file["url"]?.ToString())
            .FirstOrDefault(url => IsDownloadFrom(url, "cdn.modrinth.com"));
    }

    private static string? CurseForgeSample(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root || root["data"] is not JsonArray files) return null;
        return files.OfType<JsonObject>().Select(file => file["downloadUrl"]?.ToString())
            .FirstOrDefault(url => IsDownloadFrom(url, "edge.forgecdn.net", "mediafilez.forgecdn.net", "media.forgecdn.net"));
    }

    private static bool IsDownloadFrom(string? url, params string[] hosts) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);
}
