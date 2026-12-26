using PCL;
using PCL.Core.IO.Net;

namespace BedrockDataRegression;

internal static class FileSystemTests
{
    internal static void Run(RegressionSuite suite)
    {
        suite.Check("junction aliases share the same download lock before the file exists", directory =>
        {
            var real = directory.MakeDirectory("libraries");
            var alias = directory.At("linked-libraries");
            directory.CreateJunction(alias, real);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var first = DownloadPathLock.AcquireAsync(Path.Combine(real, "nested", "file.jar"), timeout.Token)
                .GetAwaiter().GetResult();
            var waiting = DownloadPathLock.AcquireAsync(Path.Combine(alias, "nested", "file.jar"), timeout.Token);
            Assert.True(!waiting.IsCompleted, "The junction alias bypassed the first writer.");
            first.Dispose();
            using var second = waiting.GetAwaiter().GetResult();
        });

        foreach (var relativePath in new[] { "Minecraft.Windows.exe", "Content/data.bin", @"Content\data.bin", "Minecraft Preview/config.json" })
        {
            suite.Check("path accepts " + relativePath, directory =>
            {
                var root = directory.MakeDirectory("extract");
                var result = BedrockFileSystem.GetChildPath(root, relativePath);
                var normalized = relativePath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                Assert.Equal(Path.Combine(root, normalized), result, "Safe relative path changed.");
                TestDirectory.RequireContained(root, result);
            });
        }

        foreach (var relativePath in new[]
                 {
                     "", " ", ".", "..", "../outside.txt", @"..\outside.txt", @"Content\..\outside.txt",
                     @"C:\outside.txt", "C:outside.txt", @"\\server\share\outside.txt", "//server/share/outside.txt",
                     @"\outside.txt", "/outside.txt", "file:stream", "file::$DATA", "folder.", "folder ",
                     "CON.txt", "prn", "AUX.json", "nul", "COM1.bin", "lpt9", "dir//file", @"dir\\file",
                     "dir/?file", "dir/*file", "dir/\"file", "dir/fi|le", "dir/fi<le", "dir/fi>le", "file\0", "file\n"
                 })
        {
            suite.Check("path rejects " + relativePath.Replace("\0", "\\0").Replace("\n", "\\n"), directory =>
            {
                var root = directory.MakeDirectory("extract");
                directory.Write("outside.txt", "outside-data");
                Assert.Rejected(() => BedrockFileSystem.GetChildPath(root, relativePath));
                Assert.Equal("outside-data", File.ReadAllText(directory.At("outside.txt")), "Path validation modified unrelated data.");
            });
        }

        suite.Check("path rejects a child junction", directory =>
        {
            var root = directory.MakeDirectory("extract");
            var target = directory.MakeDirectory("outside");
            directory.Write("outside/victim.txt", "outside-data");
            directory.CreateJunction(directory.At("extract", "Content"), target);
            Assert.Rejected(() => BedrockFileSystem.GetChildPath(root, "Content/victim.txt"));
            Assert.Equal("outside-data", File.ReadAllText(directory.At("outside", "victim.txt")), "Junction target changed.");
        });

        suite.Check("path rejects a junction as extraction root", directory =>
        {
            var target = directory.MakeDirectory("outside");
            var root = directory.At("extract");
            directory.CreateJunction(root, target);
            Assert.Rejected(() => BedrockFileSystem.GetChildPath(root, "victim.txt"));
            Assert.True(!File.Exists(directory.At("outside", "victim.txt")), "Root junction target changed.");
        });

        suite.Check("path rejects a dangling junction", directory =>
        {
            var root = directory.MakeDirectory("extract");
            var target = directory.MakeDirectory("outside");
            directory.CreateJunction(directory.At("extract", "Content"), target);
            directory.Delete(target);
            Assert.Rejected(() => BedrockFileSystem.GetChildPath(root, "Content/victim.txt"));
            Assert.True(!Directory.Exists(target), "Validation recreated a dangling junction target.");
        });

        suite.Check("replace directory swaps source and destination", directory =>
        {
            var source = directory.MakeDirectory("source");
            var destination = directory.MakeDirectory("destination");
            directory.Write("source/level.dat", "new-world");
            directory.Write("destination/level.dat", "old-world");
            BedrockFileSystem.ReplaceDirectory(source, destination);
            Assert.Equal("new-world", File.ReadAllText(directory.At("destination", "level.dat")), "Replacement content was not installed.");
            Assert.True(!Directory.Exists(source), "Staging directory was not moved.");
            Assert.Equal(0, Directory.GetFiles(directory.Root, "destination.pcl-old-*", SearchOption.TopDirectoryOnly).Length,
                "Replaced old directory was not cleaned up.");
        });

        suite.Check("replace directory creates a missing destination", directory =>
        {
            var source = directory.MakeDirectory("source");
            directory.Write("source/level.dat", "fresh-world");
            BedrockFileSystem.ReplaceDirectory(source, directory.At("parent", "destination"));
            Assert.Equal("fresh-world", File.ReadAllText(directory.At("parent", "destination", "level.dat")),
                "Fresh world was not installed.");
        });

        suite.Check("replace directory rejects a junction source", directory =>
        {
            var source = directory.At("source");
            var target = directory.MakeDirectory("outside");
            directory.Write("outside/victim.txt", "untouched");
            directory.CreateJunction(source, target);
            directory.MakeDirectory("destination");
            Assert.Rejected(() => BedrockFileSystem.ReplaceDirectory(source, directory.At("destination")));
            Assert.Equal("untouched", File.ReadAllText(directory.At("outside", "victim.txt")), "Junction target changed.");
        });
    }
}
