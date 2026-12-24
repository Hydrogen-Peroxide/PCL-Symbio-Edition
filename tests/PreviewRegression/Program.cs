using System.IO;
using System.Windows.Threading;
using fNbt;
using PCLLF.WorldPreview.Core;
using PCLLF.WorldPreview.Wpf;
using PCLLF.WorldPreview.Wpf.Gpu;
using SchematicKit;

namespace PCL;

internal static class Program
{
    private static void TestLogReader()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var (line, expected) in new[]
            {
                ("[12:34:56] [Render thread/INFO]: [CHAT] <Alex> build failed ERROR FATAL", GameLogLevel.Info),
                ("[CHAT] <Alex> [ERROR] build failed", GameLogLevel.Info),
                ("[12:34:56] <Alex> [ERROR] Exception", GameLogLevel.Info),
                ("build failed ERROR WARN Exception", GameLogLevel.Info),
                ("[2026-12-19 12:34:56.123] [main/WARN] [loader/]: ERROR", GameLogLevel.Warn),
                ("[12:34:56 ERROR]: test", GameLogLevel.Error),
                ("[Server thread/FATAL]: failure", GameLogLevel.Fatal),
                ("[main/DEBUG]: WARN", GameLogLevel.Debug),
                ("[Json][error]-invalid component", GameLogLevel.Error),
                ("[12:23:34] [Scripting][warning]-API", GameLogLevel.Warn),
                ("[CHAT][error]-build failed", GameLogLevel.Info),
                ("[main/INFO]: [Json][error]-test", GameLogLevel.Info),
                ("java.lang.IllegalStateException: message", GameLogLevel.Error),
                ("Caused by: java.io.IOException", GameLogLevel.Error),
                ("\tat a.b.C.run(C.java:44)", GameLogLevel.Error),
                ("    ... 8 more", GameLogLevel.Error)
            })
            {
                if (GameLogHeader.Parse(line, GameLogLevel.Error) != expected)
                    throw new InvalidOperationException(line);
            }

            var buffer = new LaunchLogBuffer();
            buffer.Begin(@"D:\versions\demo");
            buffer.Append("register");
            var launch = buffer.Read(@"D:\versions\demo", 0, 0)!;
            buffer.Append("failed", GameLogLevel.Error);
            var delta = buffer.Read(@"D:\versions\demo", launch.Generation, 1)!;
            if (delta.Lines.Single().Level != GameLogLevel.Error ||
                buffer.Read(@"D:\versions\demo", launch.Generation, 2) != null ||
                buffer.Read(@"E:\versions\demo", 0, 0) != null)
                throw new InvalidOperationException();
            buffer.Begin(@"D:\versions\demo");
            buffer.Append("retry");
            if (buffer.Read(@"D:\versions\demo", launch.Generation, 2)!.Lines.Single().Text != "retry")
                throw new InvalidOperationException();
            Console.WriteLine("PASS launch log isolation, incremental updates and retries");

            var path = Path.Combine(folder.FullName, "latest.log");
            File.WriteAllText(path, "[12:45:01] [main/INFO]: start\n[main/WARN]: ");
            var first = InstanceLogReader.Read(path, default, default)!;
            if (first.Rows.Count != 2 || !first.Next.Partial ||
                first.Rows[1].Kind != GameLogLevel.Warn ||
                InstanceLogReader.Read(path, first.Next, default) != null) throw new InvalidOperationException();

            File.AppendAllText(path, "中文\r\n[main/ERROR]: crash\n\tat example\n");
            var next = InstanceLogReader.Read(path, first.Next, default)!;
            if (next.Reset || next.Rows.Count != 3 || next.Rows[0].Number != 2 ||
                !next.Rows[0].Text.EndsWith("中文") || next.Rows[2].Kind != GameLogLevel.Error)
                throw new InvalidOperationException();

            File.WriteAllText(path, "new session\n");
            var rotated = InstanceLogReader.Read(path, next.Next, default)!;
            if (!rotated.Reset || rotated.Rows.Single().Number != 1) throw new InvalidOperationException();

            using (var gzip = new System.IO.Compression.GZipStream(File.Create(path + ".gz"),
                System.IO.Compression.CompressionMode.Compress))
            using (var writer = new StreamWriter(gzip))
                for (int i = 0; i < 6000; i++) writer.WriteLine($"[main/INFO]: {i}");
            var history = InstanceLogReader.Read(path + ".gz", default, default)!;
            if (!history.Truncated || history.Rows.Count != InstanceLogReader.RowLimit ||
                history.Rows[^1].Number != 6000) throw new InvalidOperationException();
            using (var writer = new StreamWriter(path))
            {
                writer.WriteLine("[main/ERROR]: crash");
                for (int i = 0; i < 50000; i++) writer.WriteLine($"\tat a.b.Test.run(Test.java:{i})");
                writer.WriteLine("[main/INFO]: [CHAT] build failed");
            }
            var storm = InstanceLogReader.Read(path, default, default)!;
            if (storm.Rows.Count != InstanceLogReader.RowLimit || storm.Rows[0].Kind != GameLogLevel.Error ||
                storm.Rows[^1].Kind != GameLogLevel.Info || storm.Rows[^1].Number != 50002)
                throw new InvalidOperationException();
            Console.WriteLine("PASS header levels, chat and 50000 stack frames");
            Console.WriteLine("PASS live logs, partial lines, stack traces, rotation and compressed history");
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [STAThread]
    private static int Main()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var result = 1;
        dispatcher.InvokeAsync(async () =>
        {
            try
            {
                TestSaveFolders();
                TestLogReader();
                await TestPreview();
                result = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
            }
            finally
            {
                dispatcher.InvokeShutdown();
            }
        });
        Dispatcher.Run();
        return result;
    }

    private static void TestSaveFolders()
    {
        var root = Directory.CreateTempSubdirectory();
        var world = root.CreateSubdirectory("world");
        var other = root.CreateSubdirectory("other");
        string level = Path.Combine(world.FullName, "level.dat");
        try
        {
            if (WorldSaveFolders.Scan(root.FullName).Count != 0) throw new InvalidDataException();
            File.WriteAllBytes(level, []);
            if (WorldSaveFolders.Scan(root.FullName).Single() != world.FullName ||
                !WorldSaveFolders.AffectsList("world") ||
                !WorldSaveFolders.AffectsList(Path.Combine("world", "level.dat")) ||
                WorldSaveFolders.AffectsList(Path.Combine("world", "region", "r.0.0.mca")))
                throw new InvalidDataException();
            Console.WriteLine("PASS world discovery and level.dat changes");
        }
        finally
        {
            File.Delete(level);
            world.Delete();
            other.Delete();
            root.Delete();
        }
        foreach (var dir in Environment.GetCommandLineArgs().Skip(1))
            Console.WriteLine("Save count " + WorldSaveFolders.Scan(dir).Count);
    }

    private static async Task TestPreview()
    {
        var root = Directory.CreateTempSubdirectory();
        string file = Path.Combine(root.FullName, "fixture.nbt");
        string path = Path.Combine(root.FullName, "pins.json");
        try
        {
            var pins = new WorldPinStore(path);
            var pin = new WorldPin("save", WorldDimension.Nether, -70, 25, 34, "test");
            pins.Save(pin);
            if (pins.Load("save").Single() != pin || pins.Load("seed").Count != 0) throw new InvalidDataException();
            pins.Save(pin, true);
            if (pins.Load("save").Count != 0) throw new InvalidDataException();
            using var viewport = new HybridMapViewport(new SeedWorldSource(42, "1.20"), forceCpu: true);
            using var light = new HybridMapViewport(new SeedWorldSource(42, "1.20"), forceCpu: true, lowUsage: true);
            light.SelectMode(WorldCameraMode.Plan);
            if (!viewport.Animations || light.Animations || light.Is3D) throw new InvalidOperationException();
            light.SelectMode(WorldCameraMode.Free);
            if (!light.Is3D) throw new InvalidOperationException();
            viewport.Navigate(WorldDimension.Nether, -70, 34, 120);
            viewport.SelectMode(WorldCameraMode.Free);
            if (viewport.Dimension != WorldDimension.Nether || !viewport.Is3D) throw new InvalidOperationException();

            static NbtList Vector(string name, int x, int y, int z) =>
                new(name, [new NbtInt(x), new NbtInt(y), new NbtInt(z)]);
            var nbt = new NbtFile(new NbtCompound("")
            {
                Vector("size", 1, 2, 1),
                new NbtList("palette", [new NbtCompound { new NbtString("Name", "minecraft:stone") }]),
                new NbtList("blocks", [
                    new NbtCompound { Vector("pos", 0, 0, 0), new NbtInt("state", 0) },
                    new NbtCompound { Vector("pos", 0, 1, 0), new NbtInt("state", 0) }
                ])
            });
            nbt.SaveToFile(file, NbtCompression.GZip);
            var original = File.ReadAllBytes(file);
            using var session = await SchematicService.LoadAsync(file, null);
            if (session.BlockCounts.Single().Count != 2 || session.Textures == null) throw new InvalidDataException();
            using var viewer = new SchematicViewer3D(session.Textures, false)
            {
                FrameRenderer = D3D11VoxelRenderer.Auto(true)
            };
            await viewer.InitializeAsync(session.Data);
            viewer.VisibleTopLayer = viewer.MinLayer;
            if (viewer.MaxLayer - viewer.MinLayer != 1 || !original.SequenceEqual(File.ReadAllBytes(file)))
                throw new InvalidDataException();
            Console.WriteLine("PASS pins, viewport, NBT structure, block counts, layer selection and read-only input");
        }
        finally
        {
            File.Delete(file);
            File.Delete(path);
            root.Delete();
        }
    }
}
