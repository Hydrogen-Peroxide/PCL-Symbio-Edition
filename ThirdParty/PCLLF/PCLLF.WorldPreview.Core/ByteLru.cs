// SPDX-License-Identifier: MPL-2.0
#nullable enable
namespace PCLLF.WorldPreview.Core;

/// <summary>Budgeted least-recently-used cache. Eviction releases the cache reference only.
/// An in-flight frame can continue reading its immutable snapshot.</summary>
public sealed class ByteLru<TKey, TValue>(long budget) where TKey : notnull
{
    readonly Lock gate = new();
    readonly LinkedList<(TKey Key, TValue Value, long Size)> items = new();
    readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value, long Size)>> lookup = [];
    long bytes;
    public long Bytes { get { lock (gate) return bytes; } }
    public int Count { get { lock (gate) return lookup.Count; } }
    public bool TryGet(TKey key, out TValue value)
    {
        lock (gate)
        {
            if (!lookup.TryGetValue(key, out var node)) { value = default!; return false; }
            items.Remove(node);
            items.AddFirst(node);
            value = node.Value.Value;
            return true;
        }
    }
    public void Put(TKey key, TValue value, long size)
    {
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        lock (gate)
        {
            Remove(key);
            if (size > budget) return;
            while (bytes > budget - size && items.Last is { } last) Remove(last.Value.Key);
            lookup[key] = items.AddFirst((key, value, size));
            bytes += size;
        }
    }
    public void Remove(TKey key)
    {
        lock (gate)
        {
            if (!lookup.Remove(key, out var node)) return;
            items.Remove(node);
            bytes -= node.Value.Size;
        }
    }
    public void Clear() { lock (gate) { lookup.Clear(); items.Clear(); bytes = 0; } }
}
