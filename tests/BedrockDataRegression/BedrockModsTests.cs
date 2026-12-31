using System.IO.Compression;
using System.Text.Json.Nodes;
using PCL;
using PCL.Core.App;

namespace BedrockDataRegression;

internal static class BedrockModsTests
{
    internal static void Run(RegressionSuite suite)
    {
        suite.Check("Bedrock world discovery prefers the active GDK profile and skips empty roots", directory =>
        {
            directory.MakeDirectory("instance/minecraftWorlds/Incomplete");
            directory.MakeDirectory("shared/Users/Shared/games/com.mojang/resource_packs");
            directory.Write("shared/Users/123/games/com.mojang/minecraftWorlds/First/level.dat", "fixture");
            directory.Write("shared/Users/456/games/com.mojang/minecraftWorlds/Second/level.dat", "fixture");
            var candidates = ModBedrockAddons.UserProfileCandidates(directory.At("shared"), "456")
                .Prepend(directory.At("instance"));
            Assert.Equal(directory.At("shared", "Users", "456", "games", "com.mojang"),
                ModBedrockAddons.FindWorldRoot(candidates), "Expected a populated account directory.");
        });

        suite.Check("managed mods scan and toggle both DLLs and plugin folders", directory =>
        {
            var root = directory.MakeDirectory("instance");
            directory.Write("instance/mods/LeviLamina/manifest.json",
                """{"name":"LeviLamina","tooth":"github.com/LiteLDev/LeviLamina","version":"1.0.0"}""");
            directory.Write("instance/mods/LeviLamina/LeviLamina.dll", "core");
            directory.Write("instance/plugins/Example/manifest.json",
                """{"name":"Example Plugin","tooth":"github.com/Author/Example","version":"2.0.0"}""");
            directory.Write("instance/plugins/Example/Example.dll", "plugin");
            directory.Write("instance/preload/Hook.dll", "hook");

            var mods = ModBedrockManagedMods.Scan(root);
            Assert.Equal(3, mods.Count, "Expected three managed mods.");
            var core = mods.Single(mod => mod.IsRequired);
            Assert.Equal("LeviLamina", core.Name, "LeviLamina should be recognized as required.");
            var plugin = mods.Single(mod => mod.PackageId == "github.com/Author/Example");
            Assert.True(plugin.IsEnabled, "Plugin should start enabled.");

            ModBedrockManagedMods.SetEnabled(plugin, false);
            Assert.True(File.Exists(directory.At("instance", "plugins.disabled", "Example", "Example.dll")),
                "Disabled plugin folder was not moved.");
            Assert.True(!Directory.Exists(directory.At("instance", "plugins", "Example")),
                "Disabled plugin remained in scan directory.");
            Assert.Rejected(() => ModBedrockManagedMods.SetEnabled(core, false));
            Assert.True(File.Exists(directory.At("instance", "mods", "LeviLamina", "LeviLamina.dll")),
                "Required component was disabled.");

            var disabled = ModBedrockManagedMods.Scan(root).Single(mod => mod.PackageId == "github.com/Author/Example");
            ModBedrockManagedMods.SetEnabled(disabled, true);
            Assert.True(File.Exists(directory.At("instance", "plugins", "Example", "Example.dll")),
                "Re-enabled plugin was not restored.");
        });

        suite.Check("addon import detects manifest dependencies across packs", directory =>
        {
            var zip = directory.At("behavior.mcpack");
            CreateZip(zip, "manifest.json",
                """
                {
                  "header": {"name": "Main Pack", "uuid": "11111111-1111-1111-1111-111111111111", "version": [1,0,0]},
                  "modules": [{"type": "data", "uuid": "22222222-2222-2222-2222-222222222222", "version": [1,0,0]}],
                  "dependencies": [
                    {"uuid": "33333333-3333-3333-3333-333333333333", "version": [1,0,0], "name": "Library Pack"}
                  ]
                }
                """);

            using (new ScopedDataDirectory(directory.Root))
            {
                var result = ModBedrockAddons.Import([zip]);
                Assert.Equal(1, result.Imported, "Main pack was not imported.");
                Assert.Equal(1, result.MissingDependencies.Count, "Missing dependency was not reported.");
                Assert.Equal("33333333-3333-3333-3333-333333333333", result.MissingDependencies[0].Uuid,
                    "Dependency UUID mismatch.");
                Assert.Equal("Library Pack", result.MissingDependencies[0].Name, "Dependency name mismatch.");

                var entry = ModBedrockAddons.Scan().Single();
                Assert.True(entry.IsEnabled, "Imported pack should be enabled.");
                ModBedrockAddons.SetEnabled(entry, false);
                Assert.True(ModBedrockAddons.Scan().Single().IsEnabled == false, "Pack was not disabled.");
                Assert.Equal(0, ModBedrockAddons.GetMissingDependencies().Count,
                    "Disabled packs should not require their dependencies.");
            }
        });

        suite.Check("invalid addon manifest is skipped without breaking the scan", directory =>
        {
            directory.Write("versions/test-version/games/com.mojang/behavior_packs/Broken/manifest.json", "{ not json");
            directory.Write("versions/test-version/games/com.mojang/behavior_packs/Good/manifest.json",
                """
                {
                  "header": {"name": "Good Pack", "uuid": "44444444-4444-4444-4444-444444444444", "version": [1,0,0]},
                  "modules": [{"type": "data", "uuid": "55555555-5555-5555-5555-555555555555", "version": [1,0,0]}]
                }
                """);
            using (new ScopedDataDirectory(directory.Root))
            {
                var entries = ModBedrockAddons.Scan();
                Assert.Equal(1, entries.Count, "Broken manifest should be skipped.");
                Assert.Equal("Good Pack", entries[0].Name, "Valid manifest was not read.");
            }
        });

        suite.Check("world snapshot backup and restore preserve content and pre-restore backup", directory =>
        {
            var gameRoot = directory.MakeDirectory("instance");
            var saves = directory.MakeDirectory("instance/minecraftWorlds");
            directory.Write("instance/minecraftWorlds/My World/level.dat", "original-save");
            directory.Write("instance/minecraftWorlds/My World/levelname.txt", "My World");

            var snapshot = ModBedrockWorldSnapshots.Backup(directory.At("instance", "minecraftWorlds", "My World"),
                gameRoot, "My World");
            Assert.True(File.Exists(snapshot.ArchivePath), "Snapshot archive was not created.");

            directory.Write("instance/minecraftWorlds/My World/level.dat", "modified-save");
            ModBedrockWorldSnapshots.Restore(snapshot, saves, gameRoot);

            Assert.Equal("original-save", File.ReadAllText(directory.At("instance", "minecraftWorlds", "My World", "level.dat")),
                "Restored world content does not match the snapshot.");
            var backups = ModBedrockWorldSnapshots.List(gameRoot);
            Assert.Equal(2, backups.Count, "Snapshot and pre-restore backup should both exist.");
            Assert.True(backups.Any(backup => backup.Name.StartsWith("恢复前-", StringComparison.Ordinal)),
                "Pre-restore backup was not created.");
        });
    }

    private static void CreateZip(string path, string entryName, string content)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    /// <summary>把测试目录伪装成当前实例，让生产代码的数据根定位落在临时目录内。</summary>
    private sealed class ScopedDataDirectory : IDisposable
    {
        private readonly string _previousVersion;
        private readonly string _previousSelected;
        private readonly string _previousRoot;

        internal ScopedDataDirectory(string root)
        {
            _previousVersion = Config.Launch.BedrockSelectedVersion;
            _previousSelected = ModBedrockInstance.SelectedVersionId;
            _previousRoot = Config.Launch.BedrockFolder;
            Directory.CreateDirectory(Path.Combine(root, "versions", "test-version", "games", "com.mojang", "behavior_packs"));
            Config.Launch.BedrockSelectedVersion = "test-version";
            ModBedrockInstance.SelectedVersionId = "test-version";
            Config.Launch.BedrockFolder = root;
        }

        public void Dispose()
        {
            Config.Launch.BedrockFolder = _previousRoot;
            Config.Launch.BedrockSelectedVersion = _previousVersion;
            ModBedrockInstance.SelectedVersionId = _previousSelected;
        }
    }
}
