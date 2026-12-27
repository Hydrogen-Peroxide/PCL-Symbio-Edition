using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.IO.Net.Http;
using PCL.Core.Logging;
using PCL.Core.Utils.OS;
using PCL.Network;

namespace PCL;

/// <summary>
///     Resolves Java runtimes through the foojay disco API and installs the downloaded
///     archive into PCL's shared runtime directory. Inspired by PCL Living Fork's
///     JavaRuntimeCatalog: HTTPS-only metadata, published SHA-256 verification, and a
///     staged extraction before the existing runtime is replaced.
/// </summary>
internal static class ModJavaFoojay
{
    private const string ApiBase = "https://api.foojay.io/disco/v3.0/";
    private const long MaxArchiveBytes = 2L * 1024 * 1024 * 1024;
    private static readonly Regex PackageIdPattern = new(@"\A[0-9a-fA-F]{32}\z", RegexOptions.Compiled);
    private static readonly Regex FileNamePattern = new(@"\A[A-Za-z0-9][A-Za-z0-9._+-]{0,180}\.zip\z", RegexOptions.Compiled);
    private static readonly Regex Sha256Pattern = new(@"\A[0-9a-fA-F]{64}\z", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, PendingInstall> Pending =
        new(StringComparer.OrdinalIgnoreCase);

    // Test seams used by the standalone Java installer harness; the launcher leaves both null.
    internal static Func<string, CancellationToken, Task<string>>? TextLoader { get; set; }
    internal static Func<string>? RuntimeRootProvider { get; set; }

    /// <summary>Distributions supported for explicit downloads, in automatic fallback order.</summary>
    internal static readonly IReadOnlyList<(string Id, string Name)> SupportedDistributions =
    [
        ("temurin", "Eclipse Temurin"),
        ("liberica", "BellSoft Liberica"),
        ("corretto", "Amazon Corretto"),
        ("oracle_open_jdk", "Oracle OpenJDK"),
        ("graalvm_community", "GraalVM Community")
    ];

    internal sealed record JavaRuntimePackage(string Id, string Distribution, string Version, int MajorVersion,
        string Architecture, string PackageType, string FileName, long Size);

    internal sealed record JavaRuntimeArchive(Uri DownloadUri, string FileName, long Size, string Sha256);

    internal sealed class PendingInstall
    {
        internal PendingInstall(JavaRuntimePackage package, JavaRuntimeArchive archive, string stagingDirectory,
            string archivePath, string targetDirectory)
        {
            Package = package;
            Archive = archive;
            StagingDirectory = stagingDirectory;
            ArchivePath = archivePath;
            TargetDirectory = targetDirectory;
        }

        internal JavaRuntimePackage Package { get; }
        internal JavaRuntimeArchive Archive { get; }
        internal string StagingDirectory { get; }
        internal string ArchivePath { get; }
        internal string TargetDirectory { get; }
    }

    internal static bool HasPending(string archivePath) => Pending.ContainsKey(archivePath);

    internal static void CleanupPending(string archivePath)
    {
        if (Pending.TryRemove(archivePath, out var pending)) TryDeleteDirectory(pending.StagingDirectory);
    }

    internal static bool TryTakePending(string archivePath, out PendingInstall pending) =>
        Pending.TryRemove(archivePath, out pending!);

    /// <summary>Resolve the first distribution that yields a downloadable, checksummed zip.</summary>
    internal static async Task<PendingInstall> PrepareDownloadAsync(int major, string? distribution,
        CancellationToken token, string? packageType = null)
    {
        if (major is < 8 or > 99) throw new ArgumentOutOfRangeException(nameof(major));
        if (packageType is not (null or "jre" or "jdk")) throw new ArgumentOutOfRangeException(nameof(packageType));
        var vendors = string.IsNullOrWhiteSpace(distribution)
            ? SupportedDistributions.Select(item => item.Id).ToArray()
            : [distribution];

        Exception? lastError = null;
        foreach (var vendor in vendors)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var packages = await SearchAsync(major, vendor, token).ConfigureAwait(false);
                var candidates = packageType is null
                    ? packages.OrderBy(item => item.PackageType == "jre" ? 0 : 1)
                    : packages.Where(item => item.PackageType == packageType);
                foreach (var package in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var archive = await ResolveArchiveAsync(package, token).ConfigureAwait(false);
                        return CreatePending(package, archive);
                    }
                    catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                    {
                        lastError = ex;
                        ModBase.Log($"[Java] foojay {package.Distribution} {package.Version} 的安装包不可用：{ex.Message}",
                            ModBase.LogLevel.Normal);
                    }
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                lastError = ex;
                ModBase.Log($"[Java] 查询 foojay（{vendor}）Java {major} 失败：{ex.Message}", ModBase.LogLevel.Normal);
            }
        }

        var typeLabel = packageType is null ? "" : " " + packageType.ToUpperInvariant();
        throw new InvalidOperationException($"没有可用的 Java {major}{typeLabel} 下载源", lastError);
    }

    private static PendingInstall CreatePending(JavaRuntimePackage package, JavaRuntimeArchive archive)
    {
        var runtimeRoot = RuntimeRootProvider?.Invoke() ?? GetRuntimeRoot();
        Directory.CreateDirectory(runtimeRoot);
        var staging = Path.Combine(runtimeRoot, ".pcl-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var archivePath = Path.Combine(staging, "archive.zip");
        var safeVendor = Regex.Replace(package.Distribution, @"[^a-z0-9_]", "");
        var target = Path.Combine(runtimeRoot,
            $"java-runtime-{safeVendor}-{package.PackageType}-{package.MajorVersion}");
        var pending = new PendingInstall(package, archive, staging, archivePath, target);
        if (!Pending.TryAdd(archivePath, pending))
        {
            TryDeleteDirectory(staging);
            throw new InvalidOperationException("无法登记 Java 下载任务");
        }

        return pending;
    }

    internal static DownloadFile CreateDownloadFile(PendingInstall pending)
    {
        var checker = new ModBase.FileChecker(actualSize: pending.Archive.Size, hash: pending.Archive.Sha256,
            canUseExistsFile: false);
        return new DownloadFile([pending.Archive.DownloadUri.ToString()], pending.ArchivePath, checker)
        {
            VerifyAfterDownload = true
        };
    }

    /// <summary>Verify the downloaded archive, extract it into staging, then replace the runtime directory.</summary>
    internal static async Task<string> InstallAsync(PendingInstall pending, Action<double>? reportProgress,
        CancellationToken token)
    {
        var extracted = Path.Combine(pending.StagingDirectory, "extracted");
        try
        {
            reportProgress?.Invoke(0.02);
            var error = new ModBase.FileChecker(actualSize: pending.Archive.Size, hash: pending.Archive.Sha256,
                canUseExistsFile: false).Check(pending.ArchivePath);
            if (error is not null) throw new InvalidDataException("Java 安装包校验失败：" + error);

            Directory.CreateDirectory(extracted);
            await Task.Run(() => ExtractArchive(pending.ArchivePath, extracted, token, reportProgress), token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            var payloadRoot = FindPayloadRoot(extracted)
                ?? throw new InvalidDataException("Java 安装包中缺少 bin/java.exe");
            reportProgress?.Invoke(0.9);
            var target = pending.TargetDirectory;
            var runtimeRoot = Path.GetDirectoryName(target)
                ?? throw new InvalidDataException("Java 运行时目录无效");
            var backupRoot = Directory.GetParent(runtimeRoot)?.FullName ?? runtimeRoot;
            var backup = Path.Combine(backupRoot, ".pcl-java-old-" + Guid.NewGuid().ToString("N"));
            var movedOld = false;
            var installed = false;
            try
            {
                if (Directory.Exists(target))
                {
                    Directory.Move(target, backup);
                    movedOld = true;
                }

                Directory.Move(payloadRoot, target);
                installed = true;
            }
            catch
            {
                if (!installed && movedOld && !Directory.Exists(target) && Directory.Exists(backup))
                {
                    try
                    {
                        Directory.Move(backup, target);
                    }
                    catch (Exception rollbackError)
                    {
                        ModBase.Log($"[Java] 恢复原 Java 运行时失败：{rollbackError.Message}", ModBase.LogLevel.Normal);
                    }
                }

                throw;
            }
            finally
            {
                if (movedOld && installed) TryDeleteDirectory(backup);
            }

            reportProgress?.Invoke(1d);
            ModBase.Log($"[Java] 已安装 {pending.Package.Distribution} Java {pending.Package.Version}：{target}",
                ModBase.LogLevel.Normal);
            return target;
        }
        finally
        {
            TryDeleteDirectory(pending.StagingDirectory);
        }
    }

    private static string GetMinecraftDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

    private static string GetRuntimeRoot() => Path.Combine(GetMinecraftDirectory(), "runtime");

    private static string? FindPayloadRoot(string extracted)
    {
        if (File.Exists(Path.Combine(extracted, "bin", "java.exe"))) return extracted;
        foreach (var directory in Directory.EnumerateDirectories(extracted))
        {
            if (File.Exists(Path.Combine(directory, "bin", "java.exe"))) return directory;
        }

        return null;
    }

    private static void ExtractArchive(string archivePath, string target, CancellationToken token,
        Action<double>? reportProgress)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var files = archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name) &&
                                                     !entry.FullName.EndsWith("/", StringComparison.Ordinal)).ToList();
        var targetRoot = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var done = 0;
        foreach (var entry in files)
        {
            token.ThrowIfCancellationRequested();
            var relative = entry.FullName.Replace('\\', '/');
            if (relative.StartsWith("/", StringComparison.Ordinal) || relative.Contains(':') ||
                relative.Split('/').Any(segment => segment is ".." or "." or ""))
                throw new InvalidDataException("Java 安装包包含无效路径：" + entry.FullName);

            var destination = Path.GetFullPath(Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Java 安装包包含越界路径：" + entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
            done++;
            if (files.Count > 0) reportProgress?.Invoke(0.05 + 0.8 * done / files.Count);
        }
    }

    private static async Task<IReadOnlyList<JavaRuntimePackage>> SearchAsync(int major, string distribution,
        CancellationToken token)
    {
        var arch = SystemInfo.IsArm64System ? "aarch64" : SystemInfo.Is32BitSystem ? "x86" : "x64";
        var query = $"version={major.ToString(CultureInfo.InvariantCulture)}&latest=available" +
                    "&operating_system=windows&architecture=" + Uri.EscapeDataString(arch) +
                    "&archive_type=zip&release_status=ga&directly_downloadable=true&distro=" +
                    Uri.EscapeDataString(distribution);
        var root = await GetJsonAsync(ApiBase + "packages?" + query, token).ConfigureAwait(false);
        if (!root.TryGetProperty("result", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("foojay 返回了无效的软件包列表");

        var packages = new List<JavaRuntimePackage>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var id = ReadString(row, "id");
            var vendor = ReadString(row, "distribution");
            var type = ReadString(row, "package_type");
            var fileName = ReadString(row, "filename");
            var rowArch = ReadString(row, "architecture");
            if (!PackageIdPattern.IsMatch(id) || vendor != distribution || type is not ("jre" or "jdk") ||
                !FileNamePattern.IsMatch(fileName) || rowArch != arch ||
                ReadString(row, "operating_system") != "windows" || ReadString(row, "archive_type") != "zip" ||
                ReadString(row, "release_status") != "ga" ||
                !row.TryGetProperty("major_version", out var majorNode) || !majorNode.TryGetInt32(out var rowMajor) ||
                rowMajor != major || !row.TryGetProperty("directly_downloadable", out var direct) ||
                direct.ValueKind != JsonValueKind.True || !row.TryGetProperty("size", out var sizeNode) ||
                !sizeNode.TryGetInt64(out var size) || size is <= 0 or > MaxArchiveBytes)
                continue;

            packages.Add(new JavaRuntimePackage(id.ToLowerInvariant(), vendor, ReadString(row, "java_version"),
                major, rowArch, type, fileName, size));
        }

        return packages;
    }

    private static async Task<JavaRuntimeArchive> ResolveArchiveAsync(JavaRuntimePackage package,
        CancellationToken token)
    {
        var root = await GetJsonAsync(ApiBase + "ids/" + package.Id, token).ConfigureAwait(false);
        if (!root.TryGetProperty("result", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("foojay 返回了无效的安装包信息");
        JsonElement? detail = null;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind == JsonValueKind.Object && ReadString(row, "filename") == package.FileName)
            {
                detail = row;
                break;
            }
        }

        if (detail is null) throw new InvalidDataException("foojay 安装包信息已变化");
        var value = detail.Value;
        if (!TryHttpsUri(ReadString(value, "direct_download_uri"), out var downloadUri))
            throw new InvalidDataException("该 Java 安装包缺少有效的 HTTPS 下载链接");
        var checksumType = ReadString(value, "checksum_type").Trim().Replace("-", "").ToLowerInvariant();
        var checksum = ReadString(value, "checksum").Trim();
        if (checksumType != "sha256" || !Sha256Pattern.IsMatch(checksum))
        {
            if (checksumType == "sha256" && TryHttpsUri(ReadString(value, "checksum_uri"), out var checksumUri) &&
                checksumUri.Host.Equals(downloadUri.Host, StringComparison.OrdinalIgnoreCase) &&
                checksumUri.AbsolutePath.StartsWith(downloadUri.AbsolutePath + ".", StringComparison.Ordinal))
            {
                checksum = await ReadChecksumAsync(checksumUri, package.FileName, token).ConfigureAwait(false);
            }
        }

        if (!Sha256Pattern.IsMatch(checksum))
            throw new InvalidDataException("该 Java 安装包未提供可用的 SHA-256 校验值");
        long size = value.TryGetProperty("size", out var sizeNode) && sizeNode.TryGetInt64(out var detailSize) &&
                    detailSize is > 0 and <= MaxArchiveBytes ? detailSize : package.Size;
        if (size != package.Size)
            throw new InvalidDataException("foojay 安装包大小与列表不一致");
        return new JavaRuntimeArchive(downloadUri, package.FileName, size, checksum.ToLowerInvariant());
    }

    private static async Task<string> ReadChecksumAsync(Uri uri, string fileName, CancellationToken token)
    {
        var text = await GetTextAsync(uri.ToString(), token).ConfigureAwait(false);
        if (text.Length > 8192) text = text[..8192];
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            var hash = parts[0];
            if (!Sha256Pattern.IsMatch(hash)) continue;
            if (parts.Length == 1 || parts.Skip(1).Any(part => part.TrimStart('*').Equals(fileName,
                    StringComparison.OrdinalIgnoreCase))) return hash.ToLowerInvariant();
        }

        return "";
    }

    private static async Task<JsonElement> GetJsonAsync(string url, CancellationToken token)
    {
        var text = await GetTextAsync(url, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<string> GetTextAsync(string url, CancellationToken token)
    {
        if (TextLoader is { } loader) return await loader(url, token).ConfigureAwait(false);
        using var response = await HttpRequest.Create(url).SendAsync(
            httpCompletionOption: HttpCompletionOption.ResponseContentRead, retryTimes: 2,
            cancellationToken: token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.AsStringAsync().ConfigureAwait(false);
    }

    private static bool TryHttpsUri(string value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps &&
            parsed.IsDefaultPort && !string.IsNullOrWhiteSpace(parsed.Host))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogWrapper.Debug($"[Java] 清理临时目录失败：{path}：{ex.Message}");
        }
    }
}
