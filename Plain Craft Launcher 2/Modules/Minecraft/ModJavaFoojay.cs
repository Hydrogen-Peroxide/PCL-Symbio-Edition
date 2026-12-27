using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using PCL.Core.Logging;
using PCL.Core.Utils.OS;
using PCL.Core.IO.Net.Http;

namespace PCL;

/// <summary>
///     Resolve and download Java runtimes that Mojang does not provide via the
///     foojay disco API (Temurin / Liberica / Corretto / Oracle OpenJDK / GraalVM).
///     Mirrors the PCL Living Fork JavaRuntimeCatalog approach: download one zip,
///     extract into the shared runtime directory, then rescan.
/// </summary>
internal static class ModJavaFoojay
{
    private const string ApiBase = "https://api.foojay.io/disco/v3.0/";

    /// <summary>Distributions suitable for Minecraft, in preference order.</summary>
    private static readonly string[] Distributions =
        ["temurin", "liberica", "corretto", "oracle_open_jdk", "graalvm_community"];

    /// <summary>
    ///     Try to download the requested Java major version through foojay.
    ///     Returns the extracted runtime directory, or null when every distribution failed.
    /// </summary>
    public static async Task<string?> DownloadJavaAsync(int major, string javaName)
    {
        foreach (var distribution in Distributions)
        {
            try
            {
                var (downloadUri, size) = await ResolveAsync(major, distribution).ConfigureAwait(false);
                if (downloadUri is null) continue;

                var tempZip = Path.Combine(Path.GetTempPath(),
                    $"PCL-Java-{major}-{distribution}-{Guid.NewGuid():N}.zip");
                try
                {
                    ModBase.Log($"[Java] Downloading Java {major} from foojay ({distribution}): {downloadUri}",
                        ModBase.LogLevel.Normal);
                    await DownloadAsync(downloadUri, tempZip, size).ConfigureAwait(false);

                    // Extract into the runtime directory; the zip root may contain a single
                    // "jdk-x.y.z" folder that has to be lifted into place.
                    var target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        ".minecraft", "runtime", javaName);
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    Directory.CreateDirectory(target);
                    Extract(zipPath: tempZip, target);

                    if (!Directory.Exists(Path.Combine(target, "bin")))
                    {
                        var nested = Directory.GetDirectories(target)
                            .FirstOrDefault(dir => Directory.Exists(Path.Combine(dir, "bin")));
                        if (nested is not null)
                        {
                            foreach (var dir in Directory.GetDirectories(nested))
                                Directory.Move(dir, Path.Combine(target, Path.GetFileName(dir)));
                            foreach (var file in Directory.GetFiles(nested))
                                File.Move(file, Path.Combine(target, Path.GetFileName(file)));
                            Directory.Delete(nested, true);
                        }
                    }

                    if (!File.Exists(Path.Combine(target, "bin", "java.exe")))
                        throw new InvalidDataException("Extracted runtime is missing bin/java.exe");

                    ModBase.Log($"[Java] foojay download finished: {target}", ModBase.LogLevel.Normal);
                    return target;
                }
                finally
                {
                    if (File.Exists(tempZip)) File.Delete(tempZip);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ModBase.Log($"[Java] foojay ({distribution}) download of Java {major} failed: {ex.Message}",
                    ModBase.LogLevel.Normal);
            }
        }

        return null;
    }

    /// <summary>Query foojay for a directly downloadable zip and its expected size.</summary>
    private static async Task<(Uri? Download, long Size)> ResolveAsync(int major, string distribution)
    {
        var arch = SystemInfo.IsArm64System ? "aarch64" : SystemInfo.Is32BitSystem ? "x86" : "x64";
        var query = $"version={major}&latest=available&operating_system=windows&architecture={arch}" +
                    $"&archive_type=zip&release_status=ga&directly_downloadable=true&distro={distribution}";
        // Use the shared HttpClient (proxy handling included) instead of a bare instance.
        var requestUrl = ApiBase + "packages?" + query;
        using var response = await HttpRequest.Create(requestUrl).SendAsync().ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.AsStringAsync().ConfigureAwait(false);
        var doc = JsonDocument.Parse(json);
        foreach (var row in doc.RootElement.GetProperty("result").EnumerateArray())
        {
            // Prefer a JRE (launching Minecraft only needs one); fall back to the JDK within
            // the same distribution when no JRE build is offered.
            var packageType = row.GetProperty("package_type").GetString();
            if (packageType is not ("jre" or "jdk")) continue;
            var uriText = row.GetProperty("links").GetProperty("pkg_download_redirect").GetString();
            if (string.IsNullOrWhiteSpace(uriText)) continue;
            long size = row.TryGetProperty("size", out var sizeNode) && sizeNode.TryGetInt64(out var value)
                ? value : -1;
            return (new Uri(uriText), size);
        }

        return (null, -1);
    }

    /// <summary>Download the zip; pkg_download_redirect 302-redirects to the real CDN address.</summary>
    private static async Task DownloadAsync(Uri uri, string path, long expectedSize)
    {
        // ResponseHeadersRead so the progress-friendly copy starts as soon as headers arrive.
        using var response = await HttpRequest.Create(uri.ToString()).SendAsync().ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        await using var target = File.Create(path);
        await source.CopyToAsync(target, 81920).ConfigureAwait(false);
        await target.FlushAsync().ConfigureAwait(false);

        var actual = new FileInfo(path).Length;
        if (expectedSize > 0 && Math.Abs(actual - expectedSize) > expectedSize * 0.05)
            throw new InvalidDataException($"Downloaded size mismatch ({actual} / {expectedSize} bytes)");
    }

    /// <summary>Extract the zip, skipping signature and metadata files and guarding against path traversal.</summary>
    private static void Extract(string zipPath, string target)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith("/")) continue;
            if (entry.Name.StartsWith("_") || entry.Name.EndsWith(".sha256") || entry.Name.EndsWith(".sig")) continue;
            var dest = Path.Combine(target, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            if (!Path.GetFullPath(dest).StartsWith(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
        }
    }
}
