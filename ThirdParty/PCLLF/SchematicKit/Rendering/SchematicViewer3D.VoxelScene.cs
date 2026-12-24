// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;
using System.Windows;
using System.Windows.Media.Media3D;
using PCLLF.WorldPreview.Core;
using PCLLF.WorldPreview.Core.VoxelEngine;

namespace SchematicKit;

public sealed partial class SchematicViewer3D
{
    private VoxelScene BuildVoxelScene(IEnumerable<SchematicBlock> blocks, CancellationToken token)
    {
        int capacity = blocks.TryGetNonEnumeratedCount(out int n) ? n : 0;
        var entries = new List<BoundedVoxelVolume.BlockEntry>(capacity);
        var states = new Dictionary<WorldBlock, int>();
        var shapes = new List<VoxelMaterial?> { null };
        using var library = new VoxelMaterialLibrary(_textures);
        foreach (var block in blocks)
        {
            token.ThrowIfCancellationRequested();
            var state = new WorldBlock(block.Name, block.Properties);
            if (!states.TryGetValue(state, out int id))
            {
                if (library.Resolve(state) is { } shape)
                {
                    id = shapes.Count;
                    shapes.Add(shape);
                }
                states.Add(state, id);
            }
            if (id == 0) continue;
            entries.Add(BoundedVoxelVolume.BlockEntry.From(block.X - _bounds.MinX, block.Y - _bounds.MinY,
                block.Z - _bounds.MinZ, entries.Count, id));
        }
        var volume = new BoundedVoxelVolume((int)_bounds.Width, (int)_bounds.Height, (int)_bounds.Length, entries, shapes.ToArray(), token);
        return new(volume);
    }

    internal static bool RayOpaque(string id, string? properties, BlockModel? model) =>
        (model?.IsFullCube ?? IsFullBlock(id, properties)) && IsOpaque(id);

    internal static RayTriangle[] RayFallback(WorldBlock state, VoxelTexture top, VoxelTexture bottom, VoxelTexture side)
    {
        var id = TrimId(state.Name);
        if (id is "water" or "lava" or "bubble_column") return [];
        // The mesh builder uses disjoint unit UV rectangles to carry the face index. No atlas is allocated.
        var builder = new MeshBuilder { IsPrototype = true };
        var faces = new BlockFaces(new Rect(0, 0, 1, 1), new Rect(2, 0, 1, 1), new Rect(4, 0, 1, 1));
        if (!TryAddShaped(builder, id, state.Properties, 0, 0, 0, faces, null)) return [];
        var mesh = builder.ToMeshGeometry3D();
        var triangles = new RayTriangle[mesh.TriangleIndices.Count / 3];
        for (int i = 0; i < triangles.Length; i++)
        {
            int a = mesh.TriangleIndices[i * 3], b = mesh.TriangleIndices[i * 3 + 1], c = mesh.TriangleIndices[i * 3 + 2];
            int offset = (int)mesh.TextureCoordinates[a].X & ~1;
            Vector2 UV(int j) => new((float)(mesh.TextureCoordinates[j].X - offset), (float)mesh.TextureCoordinates[j].Y);
            Vector3 P(int j) => VoxelMaterialLibrary.P(mesh.Positions[j]);
            triangles[i] = new(P(a), P(b), P(c), UV(a), UV(b), UV(c), offset switch { 0 => top, 2 => bottom, _ => side });
        }
        return triangles;
    }

    private sealed class VoxelScene(BoundedVoxelVolume volume)
    {
        public BoundedVoxelVolume Volume => volume;
        private int Trace(Point3D eye, Vector3D direction, int height, double near, double texelsPerDepth) =>
            VoxelRayRenderer.Trace(volume, VoxelMaterialLibrary.P(eye), V(direction), height - 1, (float)near,
                (float)texelsPerDepth, false, VoxelQuality.Full, null, out _);
    }
    private static Vector3 V(Vector3D value) => new((float)value.X, (float)value.Y, (float)value.Z);
}
