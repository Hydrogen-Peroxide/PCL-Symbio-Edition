// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PCLLF.WorldPreview.Core.Worker;

public sealed record JavaHome(string Executable, int Major);

/// <summary>Only local Java and checksum-matched vanilla game code are put on the worker class path.
/// Treat instance launch arguments, accounts and mod entrypoints as out of scope for automatic preview.</summary>
public sealed class WorldGenRuntime
{
    sealed record VersionEntry(string Client, int Java, string? Mapping, int[] Libs);
    sealed record Catalog(Dictionary<string, VersionEntry> Versions, string[] Libraries);
    static readonly Lazy<Catalog> Index = new(() =>
    {
        using var metadata = typeof(WorldGenRuntime).Assembly.GetManifestResourceStream("WorldGenClients.json")!;
        return JsonSerializer.Deserialize<Catalog>(metadata, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    });
    static readonly HttpClient Network = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    { Timeout = TimeSpan.FromSeconds(25) };
    static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCL Symbio Edition");
    public static IEnumerable<string> Versions => Index.Value.Versions.Keys;
    public string VersionId { get; }
    public long Seed { get; }
    public string CacheKey { get; }
    public string JavaPath { get; }
    public string ClientJar { get; }
    readonly string? mappings;
    readonly string[] libraries;
    readonly int heap;
    internal int NeighborhoodBudget => heap >= 1536 ? 288 : 176;
    readonly WorldDataPack[] packs;
    readonly WorldLoaderProfile? loader;
    WorldGenRuntime(string java, string version, long seed, string client, string[] libraries, string? mappings,
        string hash, int heap, WorldDataPack[] packs, WorldLoaderProfile? loader)
    {
        this.loader = loader;
        JavaPath = java; Seed = seed; VersionId = version; ClientJar = client;
        this.libraries = libraries; this.mappings = mappings; this.heap = heap; this.packs = packs;
        CacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"2/{hash}/{seed}/{loader?.Fingerprint}/" +
            string.Join('/', packs.Select(p => p.Fingerprint)))));
    }
    static bool Valid(string path, string expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (path.IndexOfAny([';', '"', '\n', '\r', '*']) >= 0 || !File.Exists(path) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.SequentialScan);
        if (file.Length > 512L * 1024 * 1024) return false;
        return Convert.ToHexString(SHA1.HashData(file)).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
    static string? Alias(string selected)
    {
        var versions = Index.Value.Versions;
        if (versions.ContainsKey(selected)) return selected;
        if (!Version.TryParse(selected, out var v)) return null;
        // Insist on the precise release for installed saves. Some launcher instance labels
        // add a patch number to a known 26.x client; the digest below remains authoritative.
        return v.Major >= 26 && versions.ContainsKey(v.ToString(2)) ? v.ToString(2) : null;
    }
    public static string? FindClient(string root, string selected, string? preferred, CancellationToken ct)
    {
        string? version = Alias(selected);
        if (version == null || !Path.IsPathFullyQualified(root)) return null;
        string digest = Index.Value.Versions[version].Client;
        string Standard(string name) => Path.Combine(root, "versions", name, name + ".jar");
        if (preferred != null && Valid(preferred, digest, ct)) return preferred;
        if (Valid(Standard(selected), digest, ct)) return Standard(selected);
        if (selected != version && Valid(Standard(version), digest, ct)) return Standard(version);
        // A loader install may keep the original client under a friendly instance name.
        string directory = Path.Combine(root, "versions");
        if (Directory.Exists(directory)) foreach (var dir in Directory.EnumerateDirectories(directory).Take(2048))
        {
            ct.ThrowIfCancellationRequested();
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            string name = Path.GetFileName(dir);
            var json = new FileInfo(Path.Combine(dir, name + ".json"));
            if (!json.Exists || json.Length > 4 * 1024 * 1024 || json.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (File.ReadAllText(json.FullName).Contains(digest, StringComparison.OrdinalIgnoreCase) &&
                Valid(Standard(name), digest, ct)) return Standard(name);
        }
        return null;
    }

    public static async Task<WorldGenRuntime?> ResolveAsync(string gameRoot, string selected, long seed, string? preferred,
        IReadOnlyList<JavaHome> java, CancellationToken ct, IReadOnlyList<WorldDataPack>? packs = null, bool allowDownload = true,
        WorldLoaderProfile? loader = null)
    {
        if (loader != null && loader.GameVersion != selected) return null;
        string? version = Alias(selected);
        if (version == null || !Path.IsPathFullyQualified(gameRoot)) return null;
        var entry = Index.Value.Versions[version];
        var jvm = java.Where(j => j.Major >= entry.Java && j.Major >= 17 && Path.IsPathFullyQualified(j.Executable)
            && File.Exists(j.Executable)).OrderBy(j => j.Major).FirstOrDefault();
        if (jvm == null) return null;
        var client = FindClient(gameRoot, selected, preferred, ct);
        if (client == null) return null;
        string[] libs = new string[entry.Libs.Length];
        for (int i = 0; i < libs.Length; i++)
        {
            var artifact = Index.Value.Libraries[entry.Libs[i]].Split(' ');
            string file = Path.GetFullPath(Path.Combine(gameRoot, "libraries", artifact[0]));
            if (!Valid(file, artifact[1], ct)) return null;
            libs[i] = file;
        }
        string? mappings = null;
        if (loader?.Kind != "neoforge" && entry.Mapping is { Length: 40 } hash)
        {
            string beside = Path.Combine(Path.GetDirectoryName(client)!, "client_mappings.txt");
            string cache = Path.Combine(Home, "WorldPreviewCache", "mappings", hash + ".txt");
            if (Valid(beside, hash, ct)) mappings = beside;
            else if (Valid(cache, hash, ct)) mappings = cache;
            else
            {
                if (!allowDownload) return null;
                // The single remote resource is the official symbol table. No seed, world path or account leaves the device.
                using var response = await Network.GetAsync("https://piston-data.mojang.com/v1/objects/" + hash + "/client.txt",
                    HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(35));
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                await using var buffer = new MemoryStream();
                var part = new byte[65536];
                int n;
                while ((n = await stream.ReadAsync(part, timeout.Token).ConfigureAwait(false)) != 0)
                {
                    if (buffer.Length + n > 64 * 1024 * 1024) throw new InvalidDataException();
                    buffer.Write(part, 0, n);
                }
                if (!Convert.ToHexString(SHA1.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length))).Equals(hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("版本映射校验失败。");
                AtomicWrite(cache, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
                mappings = cache;
            }
        }
        var mem = GC.GetGCMemoryInfo();
        int heap = mem.TotalAvailableMemoryBytes < 10L * 1024 * 1024 * 1024 || mem.HighMemoryLoadThresholdBytes - mem.MemoryLoadBytes < 3L * 1024 * 1024 * 1024
            ? 1024 : 1536;
        return new(jvm.Executable, version, seed, client, libs, mappings, entry.Client, heap, packs?.ToArray() ?? [], loader);
    }

    internal static void AtomicWrite(string path, ReadOnlySpan<byte> contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(contents);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
    static string ExtractWorker()
    {
        const string name = "WorldGenWorker.jar";
        using var resource = typeof(WorldGenRuntime).Assembly.GetManifestResourceStream(name)!;
        byte[] bytes = new byte[resource.Length]; resource.ReadExactly(bytes);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        string file = Path.Combine(Home, "Native", digest, name);
        if (!File.Exists(file)) AtomicWrite(file, bytes);
        using var check = File.OpenRead(file);
        if (check.Length != bytes.Length || Convert.ToHexString(SHA256.HashData(check)) != digest) throw new InvalidDataException("生成组件校验失败。");
        return file;
    }
    internal void StagePacks(string scratch, CancellationToken ct)
    {
        loader?.Stage(scratch, ct);
        if (packs.Length == 0) return;
        using var archive = ZipFile.OpenRead(ClientJar);
        var info = archive.GetEntry("version.json");
        if (info == null || info.Length > 1024 * 1024) throw new InvalidDataException();
        using var input = info.Open();
        using var metadata = JsonDocument.Parse(input);
        var pack = metadata.RootElement.GetProperty("pack_version");
        int format = (pack.TryGetProperty("data_major", out var current) ? current : pack.GetProperty("data")).GetInt32();
        int i = 0;
        foreach (var data in packs) data.Stage(scratch, ++i, format, ct);
    }
    internal ProcessStartInfo StartInfo(string scratch)
    {
        string worker = ExtractWorker();
        var start = new ProcessStartInfo(JavaPath)
        {
            WorkingDirectory = scratch,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string key in new[] { "_JAVA_OPTIONS", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS", "CLASSPATH" }) start.Environment.Remove(key);
        loader?.Configure(start);
        string cp = string.Join(Path.PathSeparator, new[] { worker }.Concat(
            loader?.Classpath(ClientJar, libraries) ?? new[] { ClientJar }.Concat(libraries)));
        foreach (string arg in new[]{"-Djava.awt.headless=true","-Djava.io.tmpdir="+scratch,"-Duser.home="+scratch,"-XX:+ExitOnOutOfMemoryError",
                "-Xms128m","-Xmx"+heap+"m","-XX:ActiveProcessorCount="+Math.Clamp(Environment.ProcessorCount/3,2,6),
                "-cp",cp,"org.pcllf.world.Worker"}) start.ArgumentList.Add(arg);
        if (mappings != null) start.ArgumentList.Add(mappings);
        return start;
    }
}
