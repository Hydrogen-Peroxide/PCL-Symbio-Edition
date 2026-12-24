// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Buffers.Binary;
using fNbt;
using PCLLF.WorldPreview.Core;
internal static class RegionCacheTests
{
    internal static async Task Benchmark(string folder)
    {
        string region = Path.Combine(folder, "dimensions", "minecraft", "overworld", "region");
        if (!Directory.Exists(region)) region = Path.Combine(folder, "region");
        long bytes = Directory.EnumerateFiles(region, "*.mca").Sum(p => new FileInfo(p).Length);
        Check(bytes >= 500L * 1024 * 1024, "real benchmark requires 500 MiB+");
        // Same 960×600-DIP opening view at 0.6 blocks per DIP, centered on the first generated village.
        var keys = new List<TileKey>();
        for (int z = (-1264 - 180) >> 7; z <= (-1264 + 180) >> 7; z++)
            for (int x = (-1408 - 288) >> 7; x <= (-1408 + 288) >> 7; x++) keys.Add(new(0, 0, x, z, 319));
        string cache = Path.Combine(Path.GetTempPath(), "PCLLF-tile-bench-" + Guid.NewGuid().ToString("N"));
        try
        {
            for (int i = 0; i < 3; i++)
            {
                using var save = new SaveWorldSource(folder, cacheFolder: cache);
                int hits = 0, total = 0, skipped = 0;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (key, token) =>
                {
                    if (await save.RenderTileAsync(key, new(true), token) is { } tile)
                    {
                        Interlocked.Add(ref total, tile.LoadedChunks);
                        Interlocked.Add(ref hits, tile.CacheHits);
                        Interlocked.Add(ref skipped, tile.SkippedChunks);
                    }
                });
                double ms = timer.Elapsed.TotalMilliseconds;
                Console.WriteLine($"Benchmark {bytes / 1048576d:F1} MiB, {keys.Count} tiles, sample {i} {ms:F1} ms, loaded {total}, cached {hits}, skipped {skipped}");
                Check(total > 500 && skipped == 0 && (i == 0 ? hits == 0 : hits == total), "incomplete terrain benchmark");
            }
        }
        finally
        {
            string dim = Path.Combine(cache, "0");
            if (Directory.Exists(dim))
            {
                foreach (string file in Directory.GetFiles(dim, "r.*.tilecache")) File.Delete(file);
                Directory.Delete(dim); Directory.Delete(cache);
            }
        }
    }
    static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    public static async Task Run()
    {
        Check(LegacyBlocks.Convert(35, 14).Name == "minecraft:red_wool" &&
            LegacyBlocks.Convert(53, 6).Properties == "facing=south,half=top,shape=straight" &&
            LegacyBlocks.Convert(251, 3).Name == "minecraft:light_blue_concrete" &&
            LegacyBlocks.Convert(267, 5).Name == "minecraft:legacy_267_5", "legacy palette and metadata");
        // Actual lz4-java 1.12.1 encoded sequence of 800 bytes (i % 13), including end marker.
        var lz = Convert.FromBase64String("TFo0QmxvY2smGQAAACADAACiO9AJ3wABAgMEBQYHCAkKCwwNAP///VACAwQFBkxaNEJsb2NrFgAAAAAAAAAAAAAAAA==");
        Check(Lz4BlockDecoder.Decode(lz, 1024, default).SequenceEqual(Enumerable.Range(0, 800).Select(i => (byte)(i % 13))), "lz4-java");
        lz[17] ^= 4;
        try { Lz4BlockDecoder.Decode(lz, 1024, default); throw new Exception("accepted bad xxh"); }
        catch (InvalidDataException) { }
        var lru = new ByteLru<int, string>(10);
        lru.Put(0, "a", 4); lru.Put(1, "b", 5); lru.TryGet(0, out _); lru.Put(2, "c", 6);
        Check(lru.Bytes == 10 && !lru.TryGet(1, out _), "LRU eviction");
        var dir = Directory.CreateTempSubdirectory("PCLLF-CacheTest-");
        var region = dir.CreateSubdirectory("region");
        var path = Path.Combine(region.FullName, "r.0.0.mca");
        string cache = Path.Combine(dir.FullName, "cache");
        var bytes = new byte[16384];
        void Set(int cx, int stamp, string name, string state = "minecraft:full")
        {
            var compound = new NbtCompound("") {
                new NbtInt("xPos",cx), new NbtInt("zPos",0), new NbtInt("yPos",-4),
                new NbtList("sections", [new NbtCompound {
                    new NbtByte("Y",252),new NbtCompound("block_states") {
                        new NbtList("palette",[new NbtCompound {new NbtString("Name","minecraft:"+name)}]) },
                    new NbtCompound("biomes") { new NbtList("palette",[new NbtString("minecraft:plains")]) }
                }]),
                new NbtByteArray("entities",new byte[200000]),new NbtInt("DataVersion",3105) };
            compound.Add(new NbtString("Status", state));
            var nbt = new NbtFile(compound).SaveToBuffer(NbtCompression.ZLib);
            int offset = 4096 * (cx + 2);
            bytes[cx * 4 + 2] = (byte)(cx + 2); bytes[cx * 4 + 3] = 1;
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(4096 + cx * 4), stamp);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), nbt.Length + 1);
            bytes[offset + 4] = 2;
            nbt.CopyTo(bytes, offset + 5);
        }
        try
        {
            var pins = new WorldPinStore(Path.Combine(dir.FullName, "pins.json"));
            var marker = new WorldPin("s", WorldDimension.Nether, -29_999_980, 44, 201, "山崖");
            pins.Save(marker);
            pins.Save(marker with { Note = "新备注" });
            Check(pins.Load("other").Count == 0 && pins.Load("s").Single().Note == "新备注", "isolated markers");
            pins.Save(marker, true);
            Check(pins.Load("s").Count == 0, "marker removal");
            Set(0, 1, "stone"); Set(1, 1, "water"); File.WriteAllBytes(path, bytes);
            using var source = new SaveWorldSource(dir.FullName, cacheFolder: cache);
            using var shared = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            var key = new TileKey(0, 0, 0, 0, 319);
            async Task<WorldTilePixels> Sample(TileKey k) => (await source.RenderTileAsync(k, new(true), default))!;
            var initial = await Sample(key);
            Check(initial.CacheHits == 0 && initial.LoadedChunks == 2 && initial.Heights![0] == -49, "signed section");
            Check((await Sample(key)).CacheHits == 2, "warm");
            Check(source.ProbePoint(0, 0, 0, 319)!.Value.Biome == "minecraft:plains", "biome");
            Set(0, 2, "snow_block");
            shared.Write(bytes); shared.Flush();
            var next = await Sample(key);
            Check(next.CacheHits == 1 && next.Bgra[0] != initial.Bgra[0] && next.Bgra[16] == initial.Bgra[16], "incremental invalidation");
            Check((await Sample(key with { SliceY = -54 })).Heights![0] == -54, "slice contaminates cache");
            Check((await Sample(key)).CacheHits == 2, "slice did not evict surface");
            shared.Position = 8196; shared.WriteByte(50); shared.Position = 4099; shared.WriteByte(3); shared.Flush();
            var bad = await Sample(key);
            Check(bad.SkippedChunks == 1 && bad.CacheHits == 1 && source.ReadChunk(new(0, 0, 0), default).Status == ChunkStatus.TransientCorrupt, "partial damage");
            shared.Position = 8196; shared.WriteByte(2); shared.Flush();
            Check((await Sample(key)).LoadedChunks == 2, "transient recovery");
            Set(0, 4, "air", "minecraft:biomes");
            Set(1, 4, "air", "minecraft:full");
            shared.Position = 0; shared.Write(bytes); shared.Flush();
            var empties = await Sample(key);
            Check(empties.LoadedChunks == 1 && empties.Explored![0] == 0 && empties.Explored[16] == 1,
                "proto-chunk must not hide seed predictions or replace genuine empty space");
            var predicted = new WorldTilePixels(Enumerable.Repeat(unchecked((int)0xff0088ff), 128 * 128).ToArray(), 128);
            var composite = CompositeWorldTileSource.Merge(empties, predicted, .65);
            Check((uint)composite.Bgra[0] >> 24 is > 120 and < 200 && composite.Bgra[16] == 0, "known air was overwritten");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { await source.RenderTileAsync(key, new(true), canceled.Token); throw new Exception("ignored cancel"); }
            catch (OperationCanceledException) { }
        }
        finally
        {
            File.Delete(path);
            File.Delete(Path.Combine(dir.FullName, "pins.json"));
            region.Delete();
            string cached = Path.Combine(cache, "0");
            if (Directory.Exists(cached)) { File.Delete(Path.Combine(cached, "r.0.0.tilecache")); Directory.Delete(cached); Directory.Delete(cache); }
            dir.Delete();
        }
        Console.WriteLine("PASS region cache, signed sections, LZ4Block, cancellation and live writer recovery");
    }
}
