using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using PCL;
using PCL.Core.App;

namespace BedrockDataRegression;

internal static class ModpackExportTests
{
    internal static void Run(RegressionSuite suite)
    {
        suite.Check("Bedrock modpack drag detection reserves only the .mcpint extension", directory =>
        {
            Assert.True(BedrockModpackV2.IsDedicatedPackFileName(directory.At("Example.mcpint")),
                "An exported Bedrock modpack should be recognized by the drag handler.");
            Assert.True(BedrockModpackV2.IsDedicatedPackFileName(directory.At("Example.MCPINT")),
                "File extension matching should be case insensitive.");
            Assert.True(!BedrockModpackV2.IsDedicatedPackFileName(directory.At("Example.mcpint.zip")),
                "A ZIP file should still go through ordinary file handling.");
            Assert.True(!BedrockModpackV2.IsDedicatedPackFileName(directory.At("Example.mrpack")),
                "A Java modpack should still go through ordinary file handling.");
        });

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

        suite.Check("RS v2 export and import preserve the root PNG icon without touching game files", directory =>
        {
            var instance = directory.MakeDirectory("instance");
            var icon = directory.At("custom.png");
            using (var stream = new MemoryStream())
            {
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                var pixels = new byte[] { 0, 0, 255, 255, 0, 255, 0, 255, 255, 255, 0, 255, 255, 0, 255, 255 };
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(
                    System.Windows.Media.Imaging.BitmapSource.Create(2, 2, 96, 96,
                        System.Windows.Media.PixelFormats.Bgra32, null, pixels, 8)));
                encoder.Save(stream);
                File.WriteAllBytes(icon, stream.ToArray());
            }
            var result = directory.At("Icon.mcpint");
            // 正常解包后的便携版目录；测试只访问图标，不构造可执行文件。
            directory.MakeDirectory("versions/extracted/Fake Icon");
            File.WriteAllText(directory.At("game-owned-cover.png"), "game-owned icon");
            var previousRoot = Config.Launch.BedrockFolder;
            Config.Launch.BedrockFolder = directory.Root;
            try
            {
            BedrockModpackExport.Write(result, "Icon", new Version(1, 0), new Version(1, 26, 63, 1), "26.63",
                true, instance, "vanilla", [], icon);
            using (var archive = ZipFile.OpenRead(result))
            {
                var entry = archive.GetEntry("pack_icon.png");
                Assert.True(entry is not null && entry.Length == new FileInfo(icon).Length,
                    "The icon must be stored at the RS v2 root.");
            }
                Assert.True(BedrockModpackV2.TrySaveIcon(result, "Fake Icon", out var imported), "The icon was not imported.");
                Assert.True(File.ReadAllBytes(imported!).SequenceEqual(File.ReadAllBytes(icon)), "Imported bytes changed.");
                Assert.Equal("game-owned icon", File.ReadAllText(directory.At("game-owned-cover.png")),
                    "The game's resource was overwritten.");
                BedrockModpackV2.TrySaveIcon(directory.At("missing.mcpint"), "Fake Icon", out _);
                Assert.True(File.ReadAllBytes(imported!).SequenceEqual(File.ReadAllBytes(icon)), "Failed image read changed the image.");
            }
            finally { Config.Launch.BedrockFolder = previousRoot; }
        });

        suite.Check("imported cover replaces stale PNG", directory =>
        {
            var instance = directory.MakeDirectory("instance");
            directory.Write("versions/Fake Icon/PCL/.keep", "instance metadata directory");
            directory.Write("versions/Fake Icon/pack_icon.png", "older cover");
            var icon = directory.At("new.png");
            using (var stream = new MemoryStream())
            {
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(
                    System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96,
                        System.Windows.Media.PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 0 }, 4)));
                encoder.Save(stream);
                File.WriteAllBytes(icon, stream.ToArray());
            }
            var result = directory.At("Icon.mcpint");
            BedrockModpackExport.Write(result, "Icon", new Version(1, 0), new Version(1, 26, 63, 1), "26.63",
                true, instance, "vanilla", [], icon);
            var previousRoot = Config.Launch.BedrockFolder;
            Config.Launch.BedrockFolder = directory.Root;
            try
            {
                Assert.True(BedrockModpackV2.TrySaveIcon(result, "Fake Icon", out var imported), "No icon imported.");
                Assert.True(File.ReadAllBytes(imported!).SequenceEqual(File.ReadAllBytes(icon)),
                    "An older cover was not replaced.");
                Assert.True(BedrockInstanceIcon.Load(imported!) is not null, "The stored icon could not be decoded.");
            }
            finally { Config.Launch.BedrockFolder = previousRoot; }
        });

        suite.Check("actual instance copy preserves covers and nested resource pack icons", directory =>
        {
            const string sourceId = "Source [26.60]";
            const string targetId = "Copy [26.60]";
            const string packFolder = "games/com.mojang/resource_packs/Example";
            var versions = directory.MakeDirectory("versions");
            var sourcePackage = directory.MakeDirectory("versions", sourceId);
            var sourceGame = directory.MakeDirectory("versions", "extracted", sourceId);
            var sourcePack = directory.MakeDirectory("versions", "extracted", sourceId, packFolder);
            var packageIcon = WriteIcon(sourcePackage, 0);
            var instanceIcon = WriteIcon(sourceGame, 127);
            var resourcePackIcon = WriteIcon(sourcePack, 255);
            ModBedrockInstance.SetDisplayName(versions, sourceId, "Original name");

            ModBedrockInstance.CopyPortableInstance(versions, sourceId, targetId);

            AssertIcon(packageIcon, directory.At("versions", targetId));
            AssertIcon(instanceIcon, directory.At("versions", "extracted", targetId));
            AssertIcon(resourcePackIcon, directory.At("versions", "extracted", targetId, packFolder));
            Assert.Equal("Original name", ModBedrockInstance.GetDisplayName(versions, sourceId),
                "The source alias changed.");
            Assert.Equal("Original name 副本", ModBedrockInstance.GetDisplayName(versions, targetId),
                "The copied instance should receive its own alias.");

            static byte[] WriteIcon(string folder, byte blue)
            {
                using var stream = new MemoryStream();
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null, new byte[] { blue, 0, 0, 255 }, 4);
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                encoder.Save(stream);
                var data = stream.ToArray();
                File.WriteAllBytes(Path.Combine(folder, "pack_icon.png"), data);
                return data;
            }

            static void AssertIcon(byte[] expected, string folder)
            {
                var file = Path.Combine(folder, "pack_icon.png");
                Assert.True(File.Exists(file), $"The copy omitted {file}.");
                Assert.True(File.ReadAllBytes(file).SequenceEqual(expected), $"The copy changed {file}.");
            }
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
