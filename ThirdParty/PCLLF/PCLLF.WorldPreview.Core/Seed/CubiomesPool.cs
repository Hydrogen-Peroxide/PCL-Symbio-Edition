// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Runtime.InteropServices;
using static PCLLF.WorldPreview.Core.CubiomesBridge;

namespace PCLLF.WorldPreview.Core;

/// <summary>Each native generator is single-user. Pool replacement never closes an in-flight handle.</summary>
internal sealed class CubiomesPool(long seed, string version) : IDisposable
{
    readonly int capacity = Math.Clamp(Environment.ProcessorCount, 2, 8);
    readonly SemaphoreSlim available = new(Math.Clamp(Environment.ProcessorCount, 2, 8));
    readonly Lock gate = new();
    readonly List<(WorldDimension Dim, Generator Handle)> free = [];
    bool disposed;
    string[]? names;
    public int Capacity => capacity;
    public sealed class Lease(CubiomesPool owner, WorldDimension dim, Generator g) : IDisposable
    {
        public Generator Handle => g;
        public void Dispose() => owner.Return(dim, g);
    }
    public Lease Rent(WorldDimension dim, CancellationToken ct)
    {
        available.Wait(ct);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                int i = free.FindLastIndex(x => x.Dim == dim);
                if (i >= 0)
                {
                    var generator = free[i].Handle;
                    free.RemoveAt(i);
                    return new(this, dim, generator);
                }
                if (free.Count > 0)
                {
                    free[^1].Handle.Dispose();
                    free.RemoveAt(free.Count - 1);
                }
            }
            if (!SeedWorldSource.Versions.Contains(version)) throw new ArgumentException("不支持的游戏版本。");
            var handle = pcl_cb_create(version == "1.21.4" ? "1.21 WD" : version, dim, seed);
            if (handle.IsInvalid) { handle.Dispose(); throw new InvalidDataException("无法初始化种子预测。"); }
            return new(this, dim, handle);
        }
        catch { available.Release(); throw; }
    }
    void Return(WorldDimension dim, Generator generator)
    {
        lock (gate)
        {
            if (disposed) generator.Dispose();
            else free.Add((dim, generator));
        }
        available.Release();
    }
    public string[] Names(Generator g)
    {
        if (Volatile.Read(ref names) is { } previous) return previous;
        var fresh = Enumerable.Range(0, 256).Select(i => Marshal.PtrToStringUTF8(pcl_cb_name(g, i)) ?? "").ToArray();
        return Interlocked.CompareExchange(ref names, fresh, null) ?? fresh;
    }
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var item in free) item.Handle.Dispose();
            free.Clear();
        }
    }
}
