// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;

namespace PCLLF.WorldPreview.Core.VoxelEngine;

public readonly record struct VoxelBounds(int MinX, int MinY, int MinZ, int MaxX, int MaxY, int MaxZ)
{
    public bool Contains(int x, int y, int z) => x >= MinX && y >= MinY && z >= MinZ && x <= MaxX && y <= MaxY && z <= MaxZ;
}

public interface IVoxelVolume
{
    VoxelBounds Bounds { get; }
    // The caller clips to Bounds. An empty voxel may skip to the edge of its aligned 4/8/16 block cell.
    VoxelMaterial? At(int x, int y, int z, out int step);
    string BiomeAt(int x, int y, int z);
    bool HasColumn(int x, int z);
}

public readonly record struct FrameView(Vector3 Eye, Vector3 Forward, Vector3 Right, Vector3 Up,
    int Width, int Height, int Top, float Near, bool Orthographic = false)
{
    public (Vector3 Origin, Vector3 Direction) Ray(float u, float v)
    {
        var offset = Right * (2 * u - 1) + Up * (1 - 2 * v);
        return Orthographic ? (Eye + offset, Forward) : (Eye, Forward + offset);
    }
}
public interface IVoxelBackground
{
    int Sample(Vector3 origin, Vector3 direction);
    float Haze(Vector3 hit);
}
public readonly record struct VoxelQuality(bool AmbientOcclusion, bool Shadows, bool SliceEdge = true)
{
    public static VoxelQuality Full => new(true, true);
    public static VoxelQuality Motion => new(false, false);
}
public readonly record struct VoxelHit(int X, int Y, int Z, VoxelMaterial Material, Vector3 Position);
public sealed record VoxelFrame(int[] Pixels, int Width, int Height);
public interface IVoxelFrameRenderer
{
    VoxelFrame Render(IVoxelVolume volume, FrameView view, double scale, VoxelQuality quality, IVoxelBackground? background, CancellationToken token);
}
