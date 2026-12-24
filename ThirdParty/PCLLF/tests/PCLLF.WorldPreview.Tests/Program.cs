// SPDX-License-Identifier: MPL-2.0
using PCLLF.WorldPreview.Core;
using System.Diagnostics;
using System.Buffers.Binary;
using fNbt;

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}
var ct = CancellationToken.None;
await CheckRegions();
await RegionCacheTests.Run();
VoxelTests.Run();
if (Environment.GetEnvironmentVariable("PCLLF_MAP_BENCHMARK") is { Length: > 0 } largeWorld)
    await RegionCacheTests.Benchmark(largeWorld);
var camera = new HybridMapCamera();
camera.Move(-4, 0, 1);
camera.Zoom(.45, 10, 0);
Check(camera.Is3D && Math.Abs(camera.X - 1.5) < .001, "zoom anchor");
camera.Move(0, 0, .55);
Check(camera.Is3D, "hysteresis");
camera.Move(0, 0, .65);
Check(!camera.Is3D, "exit");
var flightCamera = new HybridMapCamera();
flightCamera.Move(480, 100, .22);
flightCamera.Select(WorldCameraMode.Free);
System.Numerics.Vector3 Eye() => flightCamera.Frame(0, 0, 76, 319, 800, 540, 1).Eye;
var startEye = Eye();
for (int i = 0; i < 120; i++) {
    flightCamera.Look(flightCamera.Yaw + 4, i < 60 ? -1 : 1, 800);
    Check(System.Numerics.Vector3.Distance(startEye, Eye()) < .001, "free look shifted camera position");
}
flightCamera.Fly(15, -12, 0);
Check(Math.Abs(Eye().Y - startEye.Y) < .001, "horizontal flight shifted eye height");
flightCamera.Fly(0, 0, 12);
Check(Math.Abs(Eye().Y - startEye.Y - 12) < .001, "manual ascent must remain available");
flightCamera.Select(WorldCameraMode.ThreeD);
var orbit = (flightCamera.X, flightCamera.Z, Eye().Y);
flightCamera.Look(175, -55, 800);
Check(orbit == (flightCamera.X, flightCamera.Z, Eye().Y), "3D orbit moved its target or eye height");
Console.WriteLine("PASS camera: fixed free look, horizontal flight, ascent and 3D orbit.");
Check(SeedWorldSource.ParseSeed("hello") == 99162322 && SeedWorldSource.ParseSeed("-1") == -1, "seed");
Check(SeedWorldSource.ResolveVersion("1.21.11") == "1.21.5" && SeedWorldSource.ResolveVersion("1.21.1") == "1.21.1" &&
    SeedWorldSource.ResolveVersion("26.3") == "26.2" && SeedWorldSource.ResolveVersion("1.7.10") == "1.7", "version routing");
if (OperatingSystem.IsWindows() && Environment.Is64BitProcess)
{
    using var seed = new SeedWorldSource(12345, "1.21.4");
    foreach (string version in SeedWorldSource.Versions)
    {
        using var generator = new SeedWorldSource(-1234, version);
        foreach (var dim in Enum.GetValues<WorldDimension>())
        {
            var data = await generator.RenderTileAsync(new(dim, 2, -2, 3, 64), new(), ct);
            Check(data?.Bgra.All(c => c < 0) == true, version + " " + dim);
            var col = await generator.LoadChunkAsync(new(dim, -1, 0), ct);
            Check(col is { Fidelity: ChunkFidelity.ApproximateHeightmap }, version + " terrain " + dim);
            await generator.QueryFeaturesAsync(dim, -256, -256, 256, 256, new([5, 8, 13, 18, 19, 20, 24]), ct);
        }
    }
    Check(seed.Spawn() == new WorldFeaturePin(96, -32, "出生点"), "spawn");
    var nearest = await seed.FindStructureAsync(0, -1408, -1264, 5, ct);
    Check(nearest is { X: -1408, Z: -1264 }, "structure search");
    using var zeroSeed = new SeedWorldSource(0, "1.21.4");
    var wellFrom1783 = await zeroSeed.FindStructureAsync(WorldDimension.Overworld, -1783, -3202, 16, ct);
    Check(wellFrom1783 is { Type: 16 }, "desert well search returned no result");
    var foundWell = wellFrom1783!.Value;
    long wellDx = (long)foundWell.X - (-1783), wellDz = (long)foundWell.Z - (-3202);
    long wellDistSq = wellDx * wellDx + wellDz * wellDz;
    Check(wellDistSq <= 1361L * 1361L,
        $"desert well search skipped closer candidate: got ({foundWell.X}, {foundWell.Z}) at dist {Math.Sqrt(wellDistSq):0.00}");
    var wellFrom1782 = await zeroSeed.FindStructureAsync(WorldDimension.Overworld, -1782, -3202, 16, ct);
    Check(wellFrom1782 is { X: -422, Z: -3202, Type: 16 },
        $"unexpected desert well from (-1782, -3202): {wellFrom1782}");
    var mapClampedAt1782 = await zeroSeed.QueryFeaturesAsync(WorldDimension.Overworld,
        -1782 - 2048, -3202 - 2048, -1782 + 2048, -3202 + 2048, new([16], 256), ct);
    Check(mapClampedAt1782.Count > 0 &&
        mapClampedAt1782.Any(p => p is { X: -422, Z: -3202, Type: 16 }) &&
        mapClampedAt1782.All(p => Math.Abs(p.X - (-1782)) <= 1360 && Math.Abs(p.Z - (-3202)) <= 1360),
        "QueryFeaturesAsync did not return the in-range well within the ±1360 dense structure clamp");
    var mapClampedAt1783 = await zeroSeed.QueryFeaturesAsync(WorldDimension.Overworld,
        -1783 - 2048, -3202 - 2048, -1783 + 2048, -3202 + 2048, new([16], 256), ct);
    Check(!mapClampedAt1783.Any(p => p is { X: -422, Z: -3202, Type: 16 }) &&
        mapClampedAt1783.All(p => Math.Abs(p.X - (-1783)) <= 1360 && Math.Abs(p.Z - (-3202)) <= 1360),
        "QueryFeaturesAsync did not exclude out-of-clamp desert well at (-422, -3202)");
    var stronghold = await seed.FindStructureAsync(WorldDimension.Overworld, -1676, 1988, 25, ct);
    Check(stronghold == new WorldFeaturePin(-1676, 1988, "要塞", 25), "stronghold search regression");
    var geode = await seed.FindStructureAsync(WorldDimension.Overworld, 0, 0, 17, ct);
    Check(geode is { Type: 17 }, "dense geode search returned no result");
    var foundGeode = geode!.Value;
    long geodeDistSq = (long)foundGeode.X * foundGeode.X + (long)foundGeode.Z * foundGeode.Z;
    int geodeCheckRadius = (int)Math.Ceiling(Math.Sqrt(geodeDistSq)) + 64;
    var nearbyGeodes = await seed.QueryFeaturesAsync(WorldDimension.Overworld,
        -geodeCheckRadius, -geodeCheckRadius, geodeCheckRadius, geodeCheckRadius, new([17], 2048), ct);
    Check(nearbyGeodes.Count > 0, "dense geode reference query returned no candidates");
    long minGeodeDistSq = nearbyGeodes.Min(p => (long)p.X * p.X + (long)p.Z * p.Z);
    Check(geodeDistSq == minGeodeDistSq && nearbyGeodes.Any(p => p.X == foundGeode.X && p.Z == foundGeode.Z && p.Type == 17),
        $"dense geode search did not return the nearest geode: got ({foundGeode.X}, {foundGeode.Z}) distSq={geodeDistSq}, expected minDistSq={minGeodeDistSq}");
    var biome = await seed.FindBiomeAsync(0, -1, 0, 64, "ocean", ct);
    Check(biome is { X: -1, Z: 0 }, "biome search uses selected Y");
    foreach (var dim in Enum.GetValues<WorldDimension>())
    {
        var icons = await seed.QueryFeaturesAsync(dim, -460, -460, 460, 460, new(Enumerable.Range(1, 25).ToArray(), 256), ct);
        Check(icons.All(p => SeedWorldSource.InDimension(p.Type, dim)), "invalid structure dimension");
    }
    Console.WriteLine(seed.Spawn());
    foreach (var dim in Enum.GetValues<WorldDimension>())
    {
        var tile = await seed.RenderTileAsync(new(dim, 2, -1, 0, 64), new(false, true), ct);
        var probe = seed.ProbePoint(dim, -1, 0, 64);
        Console.WriteLine($"Heights {tile?.Heights?.Min()}..{tile?.Heights?.Max()}");
        Console.WriteLine($"{dim} {probe}");
        Check(tile?.Bgra.All(i => i < 0) == true && probe?.Biome.Length > 0, "seed sample");
        var features = await seed.QueryFeaturesAsync(dim, -2048, -2048, 2048, 2048, new([5, 25, 24, 18, 19, 20]), ct);
        foreach (var f in features.DistinctBy(f => f.Type)) Console.WriteLine(f);
        Check(features.Count > 0, "structures");
        if (dim == WorldDimension.Overworld)
        {
            Check(features.Contains(new(-1408, -1264, "村庄", 5)) && features.Contains(new(-1676, 1988, "要塞", 25))
                && features.Contains(new(240, -2016, "试炼密室", 24)), "feature regression");
        }
    }
}
Console.WriteLine("World preview passed");

static async Task CheckRegions()
{
    var root = Directory.CreateTempSubdirectory("PCLLF-map-");
    var dir = root.CreateSubdirectory("region");
    string filename = Path.Combine(dir.FullName, "r.-1.-1.mca");
    string external = Path.Combine(dir.FullName, "c.-1.-1.mcc");
    try
    {
        foreach (var (version, codec) in new[] { (1343, 1), (1976, 2), (2730, 3), (2730, 130) })
        {
            var section = new NbtCompound { new NbtByte("Y", 0) };
            if (version == 1343)
            {
                var blocks = new byte[4096]; blocks[12] = 1;
                section.Add(new NbtByteArray("Blocks", blocks));
            }
            else
            {
                var palette = new NbtList("Palette", NbtTagType.Compound);
                for (int i = 0; i < 17; i++) palette.Add(new NbtCompound { new NbtString("Name", i == 16 ? "minecraft:stone" : "minecraft:air") });
                section.Add(palette);
                var states = new long[version < 2529 ? 320 : 342];
                // Index 12 spans the 64-bit boundary in the older layout.
                states[1] = version < 2529 ? 1 : 16;
                section.Add(new NbtLongArray("BlockStates", states));
            }
            var file = new NbtFile(new NbtCompound("") {new NbtInt("DataVersion",version),
                new NbtCompound("Level") {new NbtList("Sections",[section])}});
            byte[] data = file.SaveToBuffer(codec switch { 1 => NbtCompression.GZip, 3 => NbtCompression.None, _ => NbtCompression.ZLib });
            if (codec > 127) { File.WriteAllBytes(external, data); data = []; }
            byte[] region = new byte[16384];
            region[4094] = 2; region[4095] = 2;
            region[4090] = 99; region[4091] = 1;
            BinaryPrimitives.WriteInt32BigEndian(region.AsSpan(8192), 1 + data.Length);
            region[8196] = (byte)codec;
            data.CopyTo(region, 8197);
            File.WriteAllBytes(filename, region);
            using var save = new SaveWorldSource(root.FullName, cacheFolder: Path.Combine(root.FullName, "cache"));
            var tile = await save.RenderTileAsync(new(0, 0, -1, -1, 255), new(true), default);
            Check(tile?.LoadedChunks == 1 && tile.SkippedChunks == 1 && save.ProbePoint(0, -4, -16, 255)?.Block == "minecraft:stone",
                $"negative region / packed palette {version} / codec {codec}");
            Check(File.ReadAllBytes(filename).SequenceEqual(region), "region modified");
        }
    }
    finally
    {
        File.Delete(external);
        File.Delete(filename);
        var cache = Path.Combine(root.FullName, "cache", "0");
        if (Directory.Exists(cache))
        {
            File.Delete(Path.Combine(cache, "r.-1.-1.tilecache"));
            Directory.Delete(cache);
            Directory.Delete(Path.Combine(root.FullName, "cache"));
        }
        dir.Delete();
        root.Delete();
    }
}
