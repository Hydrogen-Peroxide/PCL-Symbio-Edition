// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PCLLF.WorldPreview.Core.Worker;

/// <summary>A one-preview snapshot of the loader and mods the player explicitly elected to run.
/// No launch arguments, accounts, save files or absolute paths from instance JSON are forwarded.</summary>
public sealed class WorldLoaderProfile
{
    sealed record Artifact(string File, string Digest);
    readonly Artifact[] libraries, mods;
    sealed record NeoRuntime(string Libraries, string Version, string NeoForm, Artifact Patched, Artifact Universal);
    readonly NeoRuntime? neoRuntime;
    internal string Kind { get; }
    internal string Fingerprint { get; }
    internal string GameVersion { get; }
    WorldLoaderProfile(string kind, string version, Artifact[] libs, Artifact[] content, NeoRuntime? neo)
    {
        Kind = kind; GameVersion = version; libraries = libs; mods = content;
        neoRuntime = neo;
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(kind + "/" + version + "/" + neo?.Patched.Digest + "/" + neo?.Universal.Digest + "/" +
            string.Join("/", libs.Concat(content).Select(a => a.Digest)))));
    }

    static bool AllowedPart(string part) => part.Length is > 0 and < 180 && !part.Contains("..", StringComparison.Ordinal) &&
        part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+');
    static string? ResolveArtifact(string root, string[] parts)
    {
        if (parts.Length is < 3 or > 4 || !parts.All(AllowedPart) || parts[0].Split('.').Any(p => !AllowedPart(p))) return null;
        string name = parts[1] + "-" + parts[2] + (parts.Length > 3 ? "-" + parts[3] : "") + ".jar";
        string path = Path.GetFullPath(Path.Combine(root, "libraries", parts[0].Replace('.', Path.DirectorySeparatorChar),
            parts[1], parts[2], name));
        return path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) && File.Exists(path) && !path.Contains(';') && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ?
            path : null;
    }
    static Artifact Inspect(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        if (stream.Length > 512L * 1024 * 1024) throw new InvalidDataException("加载器组件过大。");
        return new(path, Convert.ToHexString(SHA256.HashData(stream)));
    }
    public static WorldLoaderProfile? Create(string gameRoot, string instanceJson, string modsFolder,
        string expectedVersion, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(gameRoot) || !Path.IsPathFullyQualified(instanceJson) ||
           !Path.IsPathFullyQualified(modsFolder) || !File.Exists(instanceJson) ||
           new FileInfo(instanceJson).Length > 8 * 1024 * 1024 || File.GetAttributes(instanceJson).HasFlag(FileAttributes.ReparsePoint)) return null;
        using var json = JsonDocument.Parse(File.ReadAllBytes(instanceJson));
        if (!json.RootElement.TryGetProperty("libraries", out var entries) || entries.ValueKind != JsonValueKind.Array) return null;
        var coords = entries.EnumerateArray().Where(e => e.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            .Select(e => e.GetProperty("name").GetString()!.Split(':')).Where(parts => parts.Length >= 3).ToArray();
        bool fabric = coords.Any(p => p[0] == "net.fabricmc" && p[1] == "fabric-loader");
        bool neo = coords.Any(p => p[0] == "net.neoforged.fancymodloader" && p[1] == "loader");
        if (fabric == neo) return null;
        if (json.RootElement.TryGetProperty("clientVersion", out var mc) && mc.GetString() != expectedVersion) return null;
        if (fabric && expectedVersion.StartsWith("1.", StringComparison.Ordinal) &&
            !coords.Any(p => p[0] == "net.fabricmc" && p[1] == "intermediary" && p[2] == expectedVersion)) return null;
        if (neo && !coords.Any(p => p[0] == "net.neoforged.fancymodloader" && p[1] == "loader" &&
            Version.TryParse(p[2], out var ver) && ver.Major >= 10)) return null;
        NeoRuntime? runtime = null;
        if (neo)
        {
            if (!json.RootElement.TryGetProperty("arguments", out var args) || !args.TryGetProperty("game", out var gameArgs) ||
                gameArgs.ValueKind != JsonValueKind.Array) return null;
            var values = gameArgs.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray();
            string Option(string name)
            {
                int slot = Array.IndexOf(values, name);
                return slot >= 0 && slot + 1 < values.Length ? values[slot + 1] : "";
            }
            string neoVersion = Option("--fml.neoForgeVersion"), form = Option("--fml.neoFormVersion");
            if (!AllowedPart(neoVersion) || !AllowedPart(form) || Option("--fml.mcVersion") != expectedVersion) return null;
            string? patched = ResolveArtifact(gameRoot, ["net.neoforged", "minecraft-client-patched", neoVersion]);
            string? universal = ResolveArtifact(gameRoot, ["net.neoforged", "neoforge", neoVersion, "universal"]);
            if (patched == null || universal == null) return null;
            runtime = new(Path.Combine(gameRoot, "libraries"), neoVersion, form, Inspect(patched, ct), Inspect(universal, ct));
        }
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parts in coords)
        {
            ct.ThrowIfCancellationRequested();
            if (fabric && parts[0] is not ("org.ow2.asm" or "net.fabricmc")) continue;
            if (neo && (parts[0].StartsWith("org.lwjgl", StringComparison.Ordinal) || parts.Length > 3 && parts[3].Contains("native"))) continue;
            if (ResolveArtifact(gameRoot, parts) is { } file) paths.Add(file);
        }
        if (paths.Count is 0 or > 300) return null;
        var jars = new List<Artifact>();
        long bytes = 0;
        if (Directory.Exists(modsFolder) && !File.GetAttributes(modsFolder).HasFlag(FileAttributes.ReparsePoint))
        {
            foreach (string mod in Directory.EnumerateFiles(modsFolder, "*.jar").Order(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (File.GetAttributes(mod).HasFlag(FileAttributes.ReparsePoint)) continue;
                bytes += new FileInfo(mod).Length;
                if (bytes > 2L * 1024 * 1024 * 1024 || jars.Count >= 512) throw new InvalidDataException("模组总量超过预览上限。");
                using var archive = ZipFile.OpenRead(mod);
                if (fabric && archive.GetEntry("fabric.mod.json") == null ||
                   neo && archive.GetEntry("META-INF/neoforge.mods.toml") == null && archive.GetEntry("META-INF/mods.toml") == null) continue;
                jars.Add(Inspect(mod, ct));
            }
        }
        return new(fabric ? "fabric" : "neoforge", expectedVersion, paths.Select(file => Inspect(file, ct)).ToArray(), jars.ToArray(), runtime);
    }
    internal void Stage(string scratch, CancellationToken ct)
    {
        string folder = Path.Combine(scratch, "mods");
        Directory.CreateDirectory(folder);
        foreach (var lib in libraries) if (Inspect(lib.File, ct).Digest != lib.Digest) throw new InvalidDataException("加载器组件已变更。");
        if (neoRuntime is { } neo && (Inspect(neo.Patched.File, ct) != neo.Patched || Inspect(neo.Universal.File, ct) != neo.Universal))
            throw new InvalidDataException("NeoForge 组件已变更。");
        int i = 0;
        foreach (var mod in mods)
        {
            ct.ThrowIfCancellationRequested();
            string copy = Path.Combine(folder, $"mod-{i++:000}.jar");
            File.Copy(mod.File, copy);
            if (Inspect(copy, ct).Digest != mod.Digest) throw new InvalidDataException("预览期间模组已变更。");
        }
    }
    internal IEnumerable<string> Classpath(string client, IEnumerable<string> vanilla)
    {
        var all = libraries.Select(a => a.File);
        if (Kind == "fabric") return new[] { client }.Concat(all).Concat(vanilla).Distinct(StringComparer.OrdinalIgnoreCase);
        // FML discovers the patched client via libraryDirectory and the three validated version arguments.
        return all.Concat(vanilla).Distinct(StringComparer.OrdinalIgnoreCase);
    }
    internal void Configure(System.Diagnostics.ProcessStartInfo start)
    {
        start.ArgumentList.Add("-Dpcllf.world.loader=" + Kind);
        if (neoRuntime == null) return;
        foreach (string argument in new[]{"-DlibraryDirectory="+neoRuntime.Libraries,
            "-Dpcllf.world.neo="+neoRuntime.Version,"-Dpcllf.world.mc="+GameVersion,"-Dpcllf.world.neoform="+neoRuntime.NeoForm,
            "--add-opens=java.base/java.lang.invoke=ALL-UNNAMED","--add-exports=jdk.naming.dns/com.sun.jndi.dns=java.naming"})
            start.ArgumentList.Add(argument);
    }
}
