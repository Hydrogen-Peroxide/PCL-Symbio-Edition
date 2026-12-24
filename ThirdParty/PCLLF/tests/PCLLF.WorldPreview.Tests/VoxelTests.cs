// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;
using PCLLF.WorldPreview.Core;
using PCLLF.WorldPreview.Core.VoxelEngine;

internal static class VoxelTests
{
    static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    public static void Run()
    {
        var white = VoxelTexture.Solid(0xe0e0e0);
        var whiteStone = new VoxelMaterial(new("minecraft:stone"), white);
        var lamp = new VoxelMaterial(new("minecraft:sea_lantern"), white);
        var water = new VoxelMaterial(new("minecraft:water"), white);
        BoundedVoxelVolume Scene(params (int X, int Y, int Z, int State)[] cells) =>
            new(16, 16, 16, cells.Select((p, i) => BoundedVoxelVolume.BlockEntry.From(p.X, p.Y, p.Z, i, p.State)).ToList(),
                [null, whiteStone, lamp, water], default);
        int Sample(IVoxelVolume volume, float x, float z, VoxelQuality q, int top = 15) =>
            VoxelRayRenderer.Trace(volume, new(x, 18, z), -Vector3.UnitY, top, .01f, 1, true, q, null, out _);
        var test = Scene((3, 0, 3, 1), (4, 1, 3, 1), (3, 1, 4, 1));
        var ao = new VoxelQuality(true, false);
        Check((Sample(test, 3.95f, 3.95f, ao) & 255) < (Sample(test, 3.05f, 3.05f, ao) & 255), "vertex AO");
        // Side-by-side blocks must not cast a triangular shadow through the face being sampled.
        var row = Scene((6, 4, 7, 1), (7, 4, 7, 1), (8, 4, 7, 1), (9, 4, 7, 1));
        var column = Scene((7, 4, 6, 1), (7, 4, 7, 1), (7, 4, 8, 1), (7, 4, 9, 1));
        int Ray(IVoxelVolume v, Vector3 origin, Vector3 dir, VoxelQuality quality) =>
            VoxelRayRenderer.Trace(v, origin, dir, 15, .01f, 1, true, quality, null, out _) & 255;
        foreach (var (wall, normal, tangent) in new[] {
            (row, Vector3.UnitZ, Vector3.UnitX), (column, Vector3.UnitX, Vector3.UnitZ),
            (row, Vector3.UnitY, Vector3.UnitX) })
        foreach (int side in new[] { -1, 1 })
        for (int i = 0; i < 96; i++) {
            var eye = new Vector3(7.5f, 4.5f, 7.5f) - normal * (side * 4) + tangent * ((i + .5f) / 32 - 1.5f);
            int expected = Ray(wall, eye, normal * side, ao);
            int actual = Ray(wall, eye, normal * side, VoxelQuality.Full);
            Check(expected != 0 && actual == expected, $"flat wall {normal} side {side} sample {i}: {actual} vs {expected}");
        }
        var ledge = Scene((3, 0, 3, 1), (4, 2, 4, 1));
        var sideEye = new Vector3(3.5f, .5f, 7);
        Check(Ray(ledge, sideEye, -Vector3.UnitZ, VoxelQuality.Full) < Ray(ledge, sideEye, -Vector3.UnitZ, ao),
            "A real overhang must still shade a sun-facing side.");
        // A custom face at Z=0, drawn from either winding, alongside a full cube.
        foreach (bool reverse in new[] { false, true }) {
            var tri = new RayTriangle(Vector3.Zero, reverse ? Vector3.UnitY : Vector3.UnitX,
                reverse ? Vector3.UnitX : Vector3.UnitY, default, default, default, white);
            var panel = new VoxelMaterial(new("fixture:panel"), white, triangles: [tri], opaque: false);
            var joined = new BoundedVoxelVolume(16, 16, 16,
                [BoundedVoxelVolume.BlockEntry.From(3, 0, 3, 0, 1), BoundedVoxelVolume.BlockEntry.From(4, 0, 3, 1, 2)],
                [null, panel, whiteStone], default);
            var from = new Vector3(3.85f, .1f, 1);
            Check(Ray(joined, from, Vector3.UnitZ, VoxelQuality.Full) == 197, "model face inherited a false shadow");
        }
        var roof = Scene((3, 0, 3, 1), (4, 3, 4, 1));
        Check((Sample(roof, 3.5f, 3.5f, VoxelQuality.Full) & 255) < 210, "directional shadow");
        var light = Scene((3, 0, 3, 2), (4, 3, 4, 1));
        Check((Sample(light, 3.5f, 3.5f, VoxelQuality.Full) & 255) == 224, "emission");
        var shallow = Scene((3, 0, 3, 1), (3, 1, 3, 3));
        var deep = Scene((3, 0, 3, 1), (3, 1, 3, 3), (3, 2, 3, 3), (3, 3, 3, 3));
        Check(((Sample(shallow, 3.5f, 3.5f, ao) >> 16) & 255) > ((Sample(deep, 3.5f, 3.5f, ao) >> 16) & 255), "water thickness");
        Check((Sample(shallow, 3.02f, 3.5f, ao, 0) & 255) > (Sample(shallow, 3.5f, 3.5f, ao, 0) & 255), "cut edge");
        var dirt = VoxelTexture.Solid(0x956034);
        var mask = new VoxelTexture(Enumerable.Range(0, 256).Select(n => n < 64 ? -1 : 0).ToArray());
        var grass = new VoxelMaterial(new("minecraft:grass_block"), white, dirt, dirt, sideOverlay: mask);
        var patch = new BoundedVoxelVolume(16, 16, 16, [BoundedVoxelVolume.BlockEntry.From(3, 0, 3, 0, 1)], [null, grass], default);
        int Pixel(Vector3 eye, Vector3 dir) => VoxelRayRenderer.Trace(patch, eye, dir, 15, .01f, 1, true, VoxelQuality.Motion, null, out _);
        bool Green(int p) => ((p >> 8) & 255) > ((p >> 16) & 255);
        Check(Green(Pixel(new(3.5f, .95f, 1), Vector3.UnitZ)) && !Green(Pixel(new(3.5f, .2f, 1), Vector3.UnitZ)) &&
            !Green(Pixel(new(3.5f, -1, 3.5f), Vector3.UnitY)), "grass mask tinted the dirt");
        Check(new VoxelMaterial(new("minecraft:cherry_leaves"), white).Tint == VoxelTint.None &&
            new VoxelMaterial(new("minecraft:sugar_cane"), white).Tint == VoxelTint.Grass, "vegetation tint classification");

        // Two columns with a light-level discontinuity. Both faces must use the same shared edge.
        var join = new VoxelChunkWindow();
        var flat = new FlatVoxelMaterials();
        foreach (int x in new[] { 0, 1 })
        {
            var col = new ChunkColumnData(new ChunkKey(0, x, 0), 3105);
            col.Sections[0] = new(0, [new WorldBlock("minecraft:stone")], null, [], null);
            col.Sections[1] = new(1, [new WorldBlock("minecraft:air")], null, [], null, x == 0 ? new byte[2048] : null);
            join.Publish(new ChunkSlot(col, flat, default));
        }
        var span = join.Snapshot(new(0, 0, 0), 1, WorldHeight.For(0));
        float At(int x, float u) => VoxelLighting.Ambient(span, x, 15, 5, 1, 1, new(u, 1, .5f), 319);
        Check(At(15, .1f) < At(15, .9f) && At(16, .1f) < At(16, .9f) &&
            Math.Abs(At(15, 1) - At(16, 0)) < .0001f, "smooth lighting seam at chunk edge");
        Console.WriteLine("PASS grass fringe, dirt, vegetation tints and continuous light across chunk edges.");
        var cells = new VoxelChunkWindow();
        var mat = new FlatVoxelMaterials();
        foreach (int coord in new[] { -29_999_984, 29_999_984 })
        {
            var key = new ChunkKey(0, coord >> 4, coord >> 4);
            ChunkSlot Make(ChunkFidelity fidelity, string name)
            {
                var col = new ChunkColumnData(key, 3105) { Fidelity = fidelity };
                col.Sections.Add(-3, new(-3, [new WorldBlock(name)], null, [], null));
                return new(col, mat, default);
            }
            var low = Make(ChunkFidelity.ApproximateHeightmap, "minecraft:sand");
            cells.Publish(low);
            var before = cells.Snapshot(key, 1, WorldHeight.For(0));
            cells.Publish(Make(ChunkFidelity.FullBlocks, "minecraft:stone"));
            cells.Publish(low);
            var after = cells.Snapshot(key, 1, WorldHeight.For(0));
            Check(before.At(0, -33, 0, out _)?.State.Name == "minecraft:sand" && after.At(0, -33, 0, out _)?.State.Name == "minecraft:stone", "fidelity swap");
            Check(after.Exact == 1 && after.OriginX == coord && after.At(-1, -33, 0, out _) == null, "window boundary");
            var view = new FrameView(new(.25f, 16, .25f), -Vector3.UnitY, Vector3.UnitX, -Vector3.UnitZ, 200, 200, 320, .01f, true);
            var hit = VoxelRayRenderer.Pick(after, view, .5f, .5f);
            Check(hit?.Y == -33 && hit.Value.Position.X == .25f && hit.Value.X + after.OriginX == coord, "far precision");
        }
        var all = VoxelChunkWindow.Spiral(new(0, -7, -7), 7).ToArray();
        Check(all.Length == 225 && all.Distinct().Count() == 225, "spiral");
        Check(cells.Bytes <= VoxelChunkWindow.DefaultBudget, "budget");
        Console.WriteLine("PASS shared voxel shading, morph-free chunk replacement, signed far coordinates");
    }
}
