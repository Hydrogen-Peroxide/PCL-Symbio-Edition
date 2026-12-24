// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;

namespace PCLLF.WorldPreview.Core.VoxelEngine;

/// <summary>Morton ordered 8³ bricks and octant masks, shared by all schematic sizes.</summary>
public sealed class BoundedVoxelVolume : IVoxelVolume
{
    public readonly record struct BlockEntry(ulong Key, int Order, int State)
    {
        public static BlockEntry From(int x, int y, int z, int order, int state)
        {
            if (x < 0 || y < 0 || z < 0) throw new ArgumentOutOfRangeException(nameof(x));
            return new((BrickKey(x >> 3, y >> 3, z >> 3) << 9) | (uint)LocalIndex(x, y, z), order, state);
        }
    }
    public bool HasColumn(int x, int z) => (uint)x < _width && (uint)z < _length;
    internal IEnumerable<(int X, int Y, int Z)> OccupiedBricks()
    {
        foreach (var key in _keys) yield return (Gather(key) * 8, Gather(key >> 1) * 8, Gather(key >> 2) * 8);
    }
    public string BiomeAt(int x, int y, int z) => "";
    public VoxelMaterial? At(int x, int y, int z, out int step)
    {
        int index = FindBrick(x >> 3, y >> 3, z >> 3, out step);
        if (index < 0) return null;
        var brick = _bricks[index];
        int local = LocalIndex(x, y, z);
        if ((brick.OccupiedOctants & (1 << Octant(local))) == 0) { step = 4; return null; }
        step = 1;
        return _shapes[StateAt(brick, local)];
    }
    internal static int LocalIndex(int x, int y, int z) => ((y & 7) << 6) | ((z & 7) << 3) | (x & 7);

    private static ulong BrickKey(int x, int y, int z) => Spread((uint)x) | (Spread((uint)y) << 1) | (Spread((uint)z) << 2);
    private static ulong Spread(uint value)
    {
        ulong v = value & 0x1fffffU;
        v = (v | v << 32) & 0x001f00000000ffffUL;
        v = (v | v << 16) & 0x001f0000ff0000ffUL;
        v = (v | v << 8) & 0x100f00f00f00f00fUL;
        v = (v | v << 4) & 0x10c30c30c30c30c3UL;
        return (v | v << 2) & 0x1249249249249249UL;
    }

    private readonly record struct Brick(int Offset, int Count, bool Dense, byte OccupiedOctants = 0);
    public VoxelBounds Bounds { get; }
    private readonly int _width, _height, _length, _bricksX, _bricksZ;
    private readonly int[]? _directory;
    private readonly ulong[] _keys;
    private readonly Brick[] _bricks;
    private readonly ushort[] _sparseOffsets;
    private readonly int[] _states;
    readonly VoxelMaterial?[] _shapes;
    public BoundedVoxelVolume(int width, int height, int length, List<BlockEntry> entries, VoxelMaterial?[] shapes, CancellationToken token)
    {
        if (width < 1 || height < 1 || length < 1 || Math.Max(width, Math.Max(height, length)) > 2_097_152)
            throw new ArgumentOutOfRangeException(nameof(width));
        Bounds = new(0, 0, 0, width - 1, height - 1, length - 1);
        _width = width; _height = height; _length = length;
        entries.Sort(static (a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Order.CompareTo(b.Order));
        _bricksX = (_width + 7) >> 3; _bricksZ = (_length + 7) >> 3;
        long directorySize = (long)_bricksX * _bricksZ * ((_height + 7) >> 3);
        if (directorySize <= 1_500_000) _directory = new int[(int)directorySize];
        _shapes = shapes;
        var keys = new List<ulong>();
        var bricks = new List<Brick>();
        int sparseCount = 0, denseCount = 0;
        for (int i = 0; i < entries.Count;)
        {
            token.ThrowIfCancellationRequested();
            ulong key = entries[i].Key >> 9;
            int start = i++;
            while (i < entries.Count && entries[i].Key >> 9 == key) i++;
            int count = i - start;
            keys.Add(key);
            if (count >= 96) { bricks.Add(new Brick(denseCount, count, true)); denseCount += 512; }
            else { bricks.Add(new Brick(sparseCount, count, false)); sparseCount += count; }
        }
        _keys = keys.ToArray(); _bricks = bricks.ToArray();
        _sparseOffsets = new ushort[sparseCount];
        _states = new int[sparseCount + denseCount];
        int source = 0;
        for (int b = 0; b < _bricks.Length; b++)
        {
            token.ThrowIfCancellationRequested();
            var brick = _bricks[b];
            if (_directory is not null)
            {
                ulong k = _keys[b];
                int x = Gather(k), y = Gather(k >> 1), z = Gather(k >> 2);
                _directory[(y * _bricksZ + z) * _bricksX + x] = b + 1;
            }
            if (brick.Dense) _bricks[b] = brick = brick with { Offset = brick.Offset + sparseCount };
            int unique = 0;
            byte occupied = 0;
            for (int i = 0; i < brick.Count; i++)
            {
                var entry = entries[source++];
                ushort pos = (ushort)(entry.Key & 511);
                occupied |= (byte)(1 << Octant(pos));
                if (brick.Dense) _states[brick.Offset + pos] = entry.State;
                else
                {
                    if (unique == 0 || _sparseOffsets[brick.Offset + unique - 1] != pos)
                        _sparseOffsets[brick.Offset + unique++] = pos;
                    _states[brick.Offset + unique - 1] = entry.State;
                }
            }
            _bricks[b] = brick with { Count = brick.Dense ? brick.Count : unique, OccupiedOctants = occupied };
        }
    }

    private static int Gather(ulong key)
    {
        ulong v = key & 0x1249249249249249UL;
        v = (v ^ v >> 2) & 0x10c30c30c30c30c3UL;
        v = (v ^ v >> 4) & 0x100f00f00f00f00fUL;
        v = (v ^ v >> 8) & 0x001f0000ff0000ffUL;
        v = (v ^ v >> 16) & 0x001f00000000ffffUL;
        return (int)((v ^ v >> 32) & 0x1fffff);
    }

    private int FindBrick(int x, int y, int z, out int step)
    {
        step = 8;
        int slot = 0;
        if (_directory is not null)
        {
            slot = (y * _bricksZ + z) * _bricksX + x;
            int entry = Volatile.Read(ref _directory[slot]);
            if (entry > 0) return entry - 1;
            if (entry < 0) { step = -entry; return -1; }
        }
        ulong key = BrickKey(x, y, z);
        int index = Array.BinarySearch(_keys, key);
        if (index >= 0) return index;
        // The two adjacent Morton keys bound the largest aligned empty octant.
        int next = ~index;
        ulong difference = ulong.MaxValue;
        if (next > 0) difference = _keys[next - 1] ^ key;
        if (next < _keys.Length) difference = Math.Min(difference, _keys[next] ^ key);
        step <<= Math.Min(18, BitOperations.Log2(difference) / 3);
        if (_directory is not null) Volatile.Write(ref _directory[slot], -step);
        return -1;
    }

    private static int Octant(int local) => ((local >> 6) & 4) | ((local >> 4) & 2) | ((local >> 2) & 1);

    private int StateAt(Brick brick, int local)
    {
        if (brick.Dense) return _states[brick.Offset + local];
        int i = Array.BinarySearch(_sparseOffsets, brick.Offset, brick.Count, (ushort)local);
        return i < 0 ? 0 : _states[i];
    }
}
