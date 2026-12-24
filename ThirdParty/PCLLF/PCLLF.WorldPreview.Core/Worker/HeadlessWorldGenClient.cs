// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace PCLLF.WorldPreview.Core.Worker;

/// <summary>Serialized request stream with a cancellable read cursor, content-specific disk cache and a lazy JVM.</summary>
public sealed class HeadlessWorldGenClient : IExactChunkSource
{
    readonly SemaphoreSlim serial = new(1);
    readonly CancellationTokenSource lifetime = new();
    readonly WorldGenRuntime runtime;
    readonly Func<Process, IDisposable> attach;
    readonly string cache;
    readonly Timer idle;
    readonly TimeSpan timeout;
    WorldGenSession? session;
    string status = "等待区块请求";
    int closing;
    int failures;
    int cacheHits;
    // A request for a single FULL chunk can keep hundreds of neighbouring partial chunks
    // alive in vanilla. Charge their union in 4x4 chunk cells, including cancelled jumps.
    readonly HashSet<(int X, int Z)> neighborhoods = [];
    public int? ProcessId => session?.Pid;
    public string Status => Volatile.Read(ref status);
    public int CacheHits => Volatile.Read(ref cacheHits);

    public HeadlessWorldGenClient(WorldGenRuntime runtime, Func<Process, IDisposable> attach,
        string? cacheRoot = null, TimeSpan? idleTimeout = null)
    {
        this.runtime = runtime;
        this.attach = attach;
        cache = Path.Combine(cacheRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCL Symbio Edition", "WorldPreviewCache", "seeds"), runtime.CacheKey);
        timeout = idleTimeout ?? TimeSpan.FromSeconds(120);
        idle = new Timer(_ => _ = StopIfIdle(), null, Timeout.Infinite, Timeout.Infinite);
    }

    string FileName(ChunkKey key) => Path.Combine(cache, ((int)key.Dimension).ToString(System.Globalization.CultureInfo.InvariantCulture),
        $"r.{key.ChunkX >> 5}.{key.ChunkZ >> 5}", $"c.{key.ChunkX}.{key.ChunkZ}.nbtz");

    static ChunkColumnData? Decode(ChunkKey key, byte[] data, CancellationToken token)
    {
        if (data.Length == 0 || data.Length > AnvilRegionReader.Limit) return null;
        try { return AnvilRegionReader.Decode(key, data, data.Length, 2, token); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            return null;
        }
    }
    ChunkColumnData? Cached(ChunkKey key, CancellationToken token)
    {
        string path = FileName(key);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is < 1 or > AnvilRegionReader.Limit ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            return Decode(key, File.ReadAllBytes(path), token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
    void Save(ChunkKey key, byte[] payload)
    {
        try { WorldGenRuntime.AtomicWrite(FileName(key), payload); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* cache is optional */ }
    }

    public async IAsyncEnumerable<ChunkColumnData> GenerateAsync(IReadOnlyList<ChunkKey> keys,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (keys.Count == 0) yield break;
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var ct = linked.Token;
        await serial.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            idle.Change(Timeout.Infinite, Timeout.Infinite);
            WorldDimension dim = keys[0].Dimension;
            if (keys.Any(k => k.Dimension != dim)) throw new ArgumentException("一次只能生成一个维度。", nameof(keys));
            var missing = new List<ChunkKey>();
            foreach (var key in keys.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                if (key.ChunkX is < -1875000 or >= 1875000 || key.ChunkZ is < -1875000 or >= 1875000) continue;
                var data = Cached(key, ct);
                if (data == null) missing.Add(key);
                else
                {
                    Interlocked.Increment(ref cacheHits);
                    yield return data;
                }
            }
            if (missing.Count == 0) { status = "已读取真实区块缓存"; yield break; }
            if (failures >= 2) { status = "生成进程不可用，显示估算地形"; yield break; }
            if (session != null && (session.Dimension != dim || session.Exited)) await Stop().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            status = "正在准备真实 3D 地形…";
            int received = 0;
            for (int offset = 0; offset < missing.Count;)
            {
                ct.ThrowIfCancellationRequested();
                if (neighborhoods.Count >= runtime.NeighborhoodBudget) await Stop().ConfigureAwait(false);
                session ??= new WorldGenSession(runtime, dim, attach, ct);
                List<ChunkKey> batch = [];
                while (offset < missing.Count && batch.Count < 441 && neighborhoods.Count < runtime.NeighborhoodBudget)
                {
                    var key = missing[offset++];
                    batch.Add(key);
                    for (int z = -2; z <= 2; z++) for (int x = -2; x <= 2; x++)
                        neighborhoods.Add(((key.ChunkX >> 2) + x, (key.ChunkZ >> 2) + z));
                }
                var expected = batch.ToHashSet();
                await using var results = session.Generate(batch, ct).GetAsyncEnumerator(ct);
                while (true)
                {
                    bool moved;
                    try { moved = await results.MoveNextAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException)
                    {
                        failures++;
                        status = "真实区块生成暂不可用，保留估算地形";
                        await Stop().ConfigureAwait(false);
                        yield break;
                    }
                    if (!moved) break;
                    var reply = results.Current;
                    if (!expected.Remove(reply.Key)) throw new InvalidDataException("区块响应与请求不符。");
                    var chunk = Decode(reply.Key, reply.Compressed, ct);
                    if (chunk == null) continue;
                    Save(reply.Key, reply.Compressed);
                    status = $"真实区块 {++received} / {missing.Count}";
                    yield return chunk;
                }
            }
            if (received != missing.Count) status = "部分区块暂时使用估算地形";
        }
        finally
        {
            if (Volatile.Read(ref closing) == 0) idle.Change(timeout, Timeout.InfiniteTimeSpan);
            serial.Release();
        }
    }
    async Task StopIfIdle()
    {
        if (!await serial.WaitAsync(0).ConfigureAwait(false)) return;
        try { await Stop().ConfigureAwait(false); }
        finally { serial.Release(); }
    }
    async Task Stop()
    {
        neighborhoods.Clear();
        var previous = session;
        session = null;
        if (previous != null) await previous.DisposeAsync().ConfigureAwait(false);
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closing, 1) != 0) return;
        lifetime.Cancel();
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            idle.Dispose();
            await Stop().ConfigureAwait(false);
            lifetime.Dispose();
        }
        finally { serial.Release(); }
    }
}
