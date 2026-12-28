using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using PCL;

namespace BedrockDataRegression;

internal static class ModpackExportTests
{
    internal static void Run(RegressionSuite suite)
    {
        suite.Check("RS v2 export round trips bundled mods and active packs", directory =>
        {
            var instance = directory.MakeDirectory("instance");
            var data = directory.MakeDirectory("game-data");
            directory.Write("instance/preload/Example.dll", "preload fixture");
            directory.Write("instance/hotinject/Optional.dll", "runtime fixture");
            directory.Write("instance/preload.disabled/Disabled.dll", "disabled fixture");
            directory.Write("instance/mods/Example/manifest.json", """{"name":"Example","entry":"Example.dll"}""");
            directory.Write("instance/mods/Example/Example.dll", "plugin fixture");
            directory.Write("instance/mods/LeviLamina/LeviLamina.dll", "loader fixture");
            directory.Write("instance/Minecraft.Windows.exe", "game fixture");
            directory.Write("game-data/minecraftWorlds/Personal/level.dat", "world fixture");
            directory.Write("game-data/resource_packs/Resource/manifest.json", AddonManifest("Resource", "resources"));
            directory.Write("game-data/behavior_packs/Behavior/manifest.json", AddonManifest("Behavior", "data"));
            directory.Write("game-data/behavior_packs.disabled/Disabled/manifest.json", AddonManifest("Disabled", "data"));

            var result = directory.At("Example.mcpint");
            var catalog = JsonNode.Parse("""{"26.63":{"ID":"1.26.6301"}}""")!.AsObject();
            var (version, versionStr) = BedrockModpackExport.ResolveGameVersion("Example [26.63]", null, catalog);
            BedrockModpackExport.Write(result, "Example", new Version(2, 1, 0), version, versionStr, true,
                instance, ModBedrockLoader.LeviLamina, ModBedrockAddons.Scan(data));

            using (var archive = ZipFile.OpenRead(result))
            {
                Assert.Equal(8, archive.Entries.Count, "The export included files outside the modpack or omitted content.");
                using var manifest = JsonDocument.Parse(archive.GetEntry("pack.json")!.Open());
                var metadata = manifest.RootElement;
                Assert.Equal(2, metadata.GetProperty("packVersion").GetInt32(), "The pack must declare RS v2.");
                Assert.Equal(63, metadata.GetProperty("versionInfo").GetProperty("version")[2].GetInt32(),
                    "The package version was not expanded for RS v2.");
            }

            var pack = BedrockModpackV2.ReadPackJson(result, out var error) ?? throw new InvalidDataException(error);
            Assert.Equal("2.1.0", pack.Version, "Wrong modpack version.");
            Assert.Equal("GDK", pack.BuildType, "Wrong game build type.");
            Assert.Equal("26.63", BedrockModpackV2.MatchVersionKey(pack.VersionStr, catalog, out _),
                "The exported version did not resolve to the original game build.");

            var manifests = BedrockModpackV2.ReadModManifest(result);
            Assert.True(manifests.LlmMods.Any(mod => mod.Name == "LeviLamina"), "Missing loader dependency.");
            Assert.Equal("Example.dll", manifests.LlmMods.Single(mod => mod.Name == "Example").EntryDll,
                "The mod manifest did not retain the bundled entry point.");

            var imported = directory.MakeDirectory("imported");
            var isolation = directory.MakeDirectory("isolated-data");
            ModBedrockIsolation.OverrideIsolationRootForTests = isolation;
            try
            {
                BedrockModpackV2.ExtractContents(result, imported, directory.At("worlds"), null, CancellationToken.None);
            }
            finally
            {
                ModBedrockIsolation.OverrideIsolationRootForTests = null;
            }
            Assert.Equal("preload fixture", File.ReadAllText(directory.At("imported/preload/Example.dll")), "Preload DLL did not round trip.");
            Assert.Equal("runtime fixture", File.ReadAllText(directory.At("imported/hotinject/Optional.dll")), "Runtime DLL did not round trip.");
            Assert.Equal("plugin fixture", File.ReadAllText(directory.At("imported/mods/Example/Example.dll")), "LeviLamina mod did not round trip.");
            Assert.True(File.Exists(directory.At("isolated-data/imported/games/com.mojang/resource_packs/Resource/manifest.json")) &&
                        File.Exists(directory.At("isolated-data/imported/games/com.mojang/behavior_packs/Behavior/manifest.json")),
                "The active resource and behavior packs did not round trip.");
        });

        suite.Check("RS v2 version resolution preserves package identity for custom instance names", directory =>
        {
            var catalog = JsonNode.Parse("""{"1.21.81":{"ID":"1.21.8103"},"27.0.22":{"ID":"1.27.22"}}""")!.AsObject();
            var (_, uwp) = BedrockModpackExport.ResolveGameVersion("Custom UWP", "1.21.8103.0", null);
            var (_, preview) = BedrockModpackExport.ResolveGameVersion("Custom Preview", "1.27.22.0", null);
            Assert.Equal("1.21.81", BedrockModpackV2.MatchVersionKey(uwp, catalog, out _), "UWP version did not round trip.");
            Assert.Equal("27.0.22", BedrockModpackV2.MatchVersionKey(preview, catalog, out _), "Preview version did not round trip.");
        });

        suite.Check("conflicting RS v2 entries preserve an existing export", directory =>
        {
            var instance = directory.MakeDirectory("instance");
            directory.Write("instance/preload/Duplicate.dll", "first fixture");
            directory.Write("instance/hotinject/Duplicate.dll", "second fixture");
            directory.Write("Existing.mcpint", "previous export");
            var path = directory.At("Existing.mcpint");
            Assert.Rejected(() => BedrockModpackExport.Write(path, "Example", new Version(1, 0, 0),
                new Version(1, 26, 63, 1), "26.63", true, instance, "vanilla", []));
            Assert.Equal("previous export", File.ReadAllText(path), "A failed export replaced an existing file.");
        });
    }

    private static string AddonManifest(string name, string type) => $$"""
        {"header":{"name":"{{name}}","uuid":"{{Guid.NewGuid()}}","version":[1,0,0]},"modules":[{"type":"{{type}}"}]}
        """;
}
