using System.IO.Compression;
using static PCL.ModBedrockLeviLamina;

namespace BedrockDataRegression;

internal static class LeviLaminaInstallTests
{
    private const string Loader = "mods/LeviLamina/LeviLamina.dll";
    private const string Dependency = "mods/PreLoader/PreLoader.dll";
    private const string Descriptor = "mods/PreLoader/bloader.json";
    private const string Marker = ".pcl-levilamina.json";
    private const string Extra = "mods/LeviLamina/lang/test.txt";
    private const string UserFile = "mods/LeviLamina/config/user.json";

    internal static void Run(RegressionSuite suite)
    {
        suite.Check("LeviLamina checks the staged dependencies even when an old DLL exists", directory =>
        {
            var packages = Seed(directory);
            var missing = packages with { Archives = [packages.Archives[0]] };
            Assert.Rejected(() => InstallPackages(directory.At("game"), missing, default));
            AssertOriginal(directory);
        });

        suite.Check("LeviLamina leaves the old installation intact on a broken second archive", directory =>
        {
            var packages = Seed(directory);
            File.WriteAllText(packages.Archives[1].ArchivePath, "broken");
            Assert.Rejected(() => InstallPackages(directory.At("game"), packages, default));
            AssertOriginal(directory);
        });

        suite.Check("LeviLamina rolls back a locked dependency and can retry", directory =>
        {
            var packages = Seed(directory);
            var root = directory.At("game");
            using (File.Open(directory.At("game", Dependency), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Rejected(() => InstallPackages(root, packages, default));
            AssertOriginal(directory);

            InstallPackages(root, packages, default);
            Assert.Equal("new core", File.ReadAllText(directory.At("game", Loader)), "Main file was not updated.");
            Assert.Equal("new dependency", File.ReadAllText(directory.At("game", Dependency)), "Dependency was not updated.");
            Assert.Equal("new data", File.ReadAllText(directory.At("game", Extra)), "New file is missing.");
            Assert.Equal("user", File.ReadAllText(directory.At("game", UserFile)), "User file was replaced.");
            using var marker = JsonDocument.Parse(File.ReadAllText(directory.At("game", Marker)));
            Assert.Equal(packages.Version, marker.RootElement.GetProperty("version").GetString(), "Wrong version.");
            using var descriptor = JsonDocument.Parse(File.ReadAllText(directory.At("game", Descriptor)));
            Assert.Equal(packages.PreLoaderVersion, descriptor.RootElement.GetProperty("version").GetString(),
                "Wrong dependency version.");
            AssertClean(directory);
        });

        suite.Check("LeviLamina restores every file if the final marker is locked", directory =>
        {
            var packages = Seed(directory);
            using (File.Open(directory.At("game", Marker), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Rejected(() => InstallPackages(directory.At("game"), packages, default));
            AssertOriginal(directory);
        });

        suite.Check("LeviLamina removes new files and folders on a failed first install", directory =>
        {
            var packages = Seed(directory);
            var root = directory.MakeDirectory("empty");
            directory.MakeDirectory("empty", Marker);
            Assert.Rejected(() => InstallPackages(root, packages, default));
            Assert.Equal(1, Directory.GetFileSystemEntries(root).Length, "Partial installation remained.");
            Assert.True(Directory.Exists(directory.At("empty", Marker)), "Existing directory was removed.");
        });

        suite.Check("LeviLamina respects cancellation during staging", directory =>
        {
            var packages = Seed(directory);
            using var source = new CancellationTokenSource();
            var archives = new CancelAfterFirst(packages.Archives, source);
            Assert.Cancelled(() => InstallPackages(directory.At("game"), packages with { Archives = archives }, source.Token));
            AssertOriginal(directory);
        });
    }

    private sealed class CancelAfterFirst(IReadOnlyList<LeviLaminaArchive> archives, CancellationTokenSource source)
        : IReadOnlyList<LeviLaminaArchive>
    {
        public int Count => archives.Count;
        public LeviLaminaArchive this[int index] => archives[index];
        public IEnumerator<LeviLaminaArchive> GetEnumerator()
        {
            yield return archives[0];
            source.Cancel();
            yield return archives[1];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static LeviLaminaPackageSet Seed(TestDirectory directory)
    {
        foreach (var path in new[] { Loader, Dependency, Descriptor, Marker })
            directory.Write("game/" + path, "old " + path);
        directory.Write("game/" + UserFile, "user");
        var core = directory.At("core.zip");
        var dependency = directory.At("dependency.zip");
        using (var zip = ZipFile.Open(core, ZipArchiveMode.Create))
        {
            Write(zip, "LeviLamina/LeviLamina.dll", "new core");
            Write(zip, "LeviLamina/lang/test.txt", "new data");
        }
        using (var zip = ZipFile.Open(dependency, ZipArchiveMode.Create))
            Write(zip, "bin/PreLoader.dll", "new dependency");

        return new LeviLaminaPackageSet("26.60.0",
        [
            new("LeviLamina", core, true, "LeviLamina/", "mods/LeviLamina"),
            new("PreLoader", dependency, false, "bin/PreLoader.dll", Dependency)
        ], "1.0.0");
    }

    private static void Write(ZipArchive zip, string path, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open());
        writer.Write(text);
    }

    private static void AssertOriginal(TestDirectory directory)
    {
        foreach (var path in new[] { Loader, Dependency, Descriptor, Marker })
            Assert.Equal("old " + path, File.ReadAllText(directory.At("game", path)), "Changed " + path);
        Assert.Equal("user", File.ReadAllText(directory.At("game", UserFile)), "User file was replaced.");
        Assert.True(!Directory.Exists(directory.At("game", "mods/LeviLamina/lang")), "New directory remained.");
        AssertClean(directory);
    }

    private static void AssertClean(TestDirectory directory) =>
        Assert.True(!Directory.EnumerateDirectories(directory.At("game"), ".pcl-levilamina-*").Any(),
            "Temporary installation data remained.");
}
