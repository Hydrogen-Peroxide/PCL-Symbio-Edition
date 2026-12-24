// SPDX-License-Identifier: MPL-2.0
#nullable enable
using PCLLF.WorldPreview.Core;
using PCLLF.WorldPreview.Core.VoxelEngine;
using PCLLF.WorldPreview.Core.Worker;
using SchematicKit;

namespace PCLLF.WorldPreview.Wpf;

public sealed record WorldAssets(string? ClientJar, string? ModsFolder);

/// <summary>One request per focus window. Loaded slots survive pans and are shared across immutable frames.</summary>
internal sealed class WorldChunkStream : IDisposable
{
    readonly CancellationTokenSource lifetime = new();
    readonly VoxelChunkWindow chunks = new();
    readonly IVoxelChunkSource source;
    readonly Func<WorldAssets>? locateAssets;
    readonly Func<CancellationToken, Task<IExactChunkSource?>>? createWorker;
    readonly Lock gate = new();
    readonly SemaphoreSlim buildGate = new(1);
    readonly bool lowUsage;
    readonly int innerRadius = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >= 16L * 1024 * 1024 * 1024 ? 10 : 7;
    int radius;
    Task<VoxelMaterialLibrary>? materials;
    Task<IExactChunkSource?>? worker;
    CancellationTokenSource? request;
    (ChunkKey Center, int Radius, int? Slice)? last;
    int changed;
    bool disposed;
    string? detail;
    public string? ClientJar { get; private set; }
    public string? Detail => Volatile.Read(ref detail);
    public bool Changed => Interlocked.Exchange(ref changed, 0) != 0;
    public long Bytes => chunks.Bytes;
    public int Radius => radius;
    public int Count => chunks.Count;
    public bool Loading => Volatile.Read(ref active) != 0;
    int active;
    public WorldChunkStream(IVoxelChunkSource source, Func<WorldAssets>? assets,
        Func<CancellationToken, Task<IExactChunkSource?>>? createWorker, bool lowUsage)
    {
        this.lowUsage = lowUsage;
        if (lowUsage) innerRadius = 4;
        this.source = source;
        locateAssets = assets;
        this.createWorker = createWorker;
    }
    public ChunkedVoxelVolume Snapshot(ChunkKey center, WorldHeight limits, int slice) => chunks.Snapshot(center, radius, limits, slice);
    public ChunkSlot? Get(ChunkKey key) => chunks.Get(key);
    public void Target(ChunkKey center, bool enter, bool prewarm, int viewRadius, int slice)
    {
        if (disposed) return;
        radius = Math.Clamp(viewRadius, innerRadius, innerRadius == 10 ? 30 : 21);
        int range = enter ? radius : prewarm && !lowUsage ? 4 : 0;
        int? band = range > innerRadius ? slice : null;
        if (last == (center, range, band)) return;
        last = (center, range, band);
        request?.Cancel();
        request?.Dispose();
        request = null;
        if (range == 0) return;
        request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = request.Token;
        var life = lifetime.Token;
        Interlocked.Increment(ref active);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(enter ? 12 : 105, token).ConfigureAwait(false);
                await buildGate.WaitAsync(token).ConfigureAwait(false);
                try { await Load(center, range, enter, slice, token, life).ConfigureAwait(false); }
                finally { buildGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!token.IsCancellationRequested) SetStatus(ex.GetBaseException().Message); }
            finally { Interlocked.Decrement(ref active); Interlocked.Exchange(ref changed, 1); }
        });
    }
    void SetStatus(string? value)
    {
        Volatile.Write(ref detail, value);
        Interlocked.Exchange(ref changed, 1);
    }
    VoxelMaterialLibrary Materials(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var assets = locateAssets?.Invoke();
            ClientJar = assets?.ClientJar;
            return new(assets?.ClientJar, assets?.ModsFolder, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus("贴图不可用，使用默认材质");
            return new(null, null, token);
        }
    }

    async Task Load(ChunkKey center, int range, bool enter, int slice, CancellationToken ct, CancellationToken life)
    {
        Task<VoxelMaterialLibrary> library;
        lock (gate)
        {
            life.ThrowIfCancellationRequested();
            library = materials ??= Task.Run(() => Materials(life), life);
        }
        var keys = VoxelChunkWindow.Spiral(center, range).Where(k => k.ChunkX is >= -1875000 and < 1875000 &&
            k.ChunkZ is >= -1875000 and < 1875000).ToArray();
        int? Band(ChunkKey key) => Math.Max(Math.Abs(key.ChunkX - center.ChunkX), Math.Abs(key.ChunkZ - center.ChunkZ)) > innerRadius
            ? slice : null;
        bool Current(ChunkSlot slot) => slot.SurfaceSlice == null || slot.SurfaceSlice == Band(slot.Key);
        // The center starts first. Decode several columns concurrently; sprite acquisition is per state.
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = lowUsage ? 2 : 4 };
        await Parallel.ForEachAsync(keys, options, async (key, token) =>
        {
            if (chunks.Get(key) is { } existing && Current(existing)) return;
            var data = await source.LoadChunkAsync(key, token).ConfigureAwait(false);
            if (data == null) return;
            var sprites = await library.WaitAsync(token).ConfigureAwait(false);
            var slot = new ChunkSlot(data, sprites, token, Band(key));
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                chunks.Publish(slot);
            }
            Interlocked.Exchange(ref changed, 1);
        }).ConfigureAwait(false);
        if (!enter || source is not SeedWorldSource || createWorker == null) return;
        ct.ThrowIfCancellationRequested();
        var missing = keys.Where(key => chunks.Get(key) is not { Fidelity: ChunkFidelity.FullBlocks } slot || !Current(slot)).ToArray();
        if (missing.Length == 0) { SetStatus(null); return; }
        SetStatus("正在准备真实 3D 地形…");
        Task<IExactChunkSource?> startup;
        lock (gate)
        {
            life.ThrowIfCancellationRequested();
            startup = worker ??= createWorker(life);
        }
        var generator = await startup.WaitAsync(ct).ConfigureAwait(false);
        if (generator == null) { SetStatus("本机无匹配的原版客户端或 Java，显示估算地形"); return; }
        var assets = await library.ConfigureAwait(false);
        int received = 0;
        await foreach (var data in generator.GenerateAsync(missing, ct).WithCancellation(ct).ConfigureAwait(false))
        {
            if (data.Fidelity != ChunkFidelity.FullBlocks || data.Key.Dimension != center.Dimension) continue;
            var slot = new ChunkSlot(data, assets, ct, Band(data.Key));
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                chunks.Publish(slot);
            }
            SetStatus($"真实区块 {++received} / {missing.Length}");
        }
        SetStatus(received == missing.Length ? null : generator.Status);
    }
    public void Stop()
    {
        last = null;
        request?.Cancel();
        request?.Dispose();
        request = null;
    }
    public void Reset()
    {
        Stop();
        chunks.Clear();
        SetStatus(null);
    }
    public void CoolDown()
    {
        Reset();
        lock (gate)
        {
            if (materials != null) _ = DisposeMaterials(materials);
            materials = null;
        }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
        lock (gate)
        {
            lifetime.Cancel();
            if (worker != null) _ = DisposeWorker(worker);
            worker = null;
            if (materials != null) _ = DisposeMaterials(materials);
            materials = null;
        }
        chunks.Clear();
        lifetime.Dispose();
    }
    static async Task DisposeWorker(Task<IExactChunkSource?> startup)
    {
        try { if (await startup.ConfigureAwait(false) is { } client) await client.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* startup failed before a client was published */ }
    }
    static async Task DisposeMaterials(Task<VoxelMaterialLibrary> startup)
    {
        try { var lib = await startup.ConfigureAwait(false); await Task.Run(lib.Dispose).ConfigureAwait(false); }
        catch (Exception) { /* cancelled during asset indexing */ }
    }
}
