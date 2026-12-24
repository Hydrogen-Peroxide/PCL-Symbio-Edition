// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Media3D;
using PCLLF.WorldPreview.Core;
using PCLLF.WorldPreview.Core.VoxelEngine;
namespace SchematicKit;

/// <summary>Lazy, per-view material pages for worlds and schematics. The source zip never crosses the render threads.</summary>
public sealed class VoxelMaterialLibrary : IVoxelMaterials, IDisposable
{
    readonly TextureAtlas? atlas;
    readonly SchematicAssets assets;
    readonly BlockModelLoader models;
    readonly Dictionary<WorldBlock, VoxelMaterial?> materials = [];
    readonly Lock gate = new();
    readonly FlatVoxelMaterials fallback = new();
    public VoxelTextureBank Bank { get; } = new();
    bool disposed;
    public VoxelMaterialLibrary(string? jarPath, string? modsDirectory, CancellationToken ct)
    {
        assets = new SchematicAssets(jarPath, modsDirectory, ct);
        models = new BlockModelLoader(assets);
    }
    internal VoxelMaterialLibrary(TextureAtlas atlas)
    {
        this.atlas = atlas;
        assets = atlas.Assets;
        models = atlas.Models;
    }
    public VoxelMaterial? Resolve(WorldBlock block)
    {
        if (block.Air) return null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (materials.TryGetValue(block, out var known)) return known;
            if (materials.Count >= 65536) return fallback.Resolve(new("minecraft:stone"));
            try { return materials[block] = Build(block); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                SchematicOptions.Log(ex, "读取地图方块材质失败");
                return materials[block] = fallback.Resolve(block);
            }
        }
    }
    VoxelMaterial? Build(WorldBlock state)
    {
        var id = SchematicAssets.NormalizeBlockId(state.Name);
        if (id is "light" or "structure_void" or "barrier") return null;
        var model = models.Get(state.Name, state.Properties);
        VoxelTexture Tile(string? texture)
        {
            if (!string.IsNullOrEmpty(texture) && !texture.StartsWith("color/", StringComparison.Ordinal))
            {
                return Bank.GetOrAdd(texture, () =>
                {
                    if (assets.TryGetTextureEntry(texture, out var entry) && entry.Length <= 2 * 1024 * 1024 &&
                       TextureAtlas.DecodeTile(entry, TextureAtlas.TintFor(texture), 16) is { } decoded)
                        return new VoxelTexture(MemoryMarshal.Cast<byte, int>(decoded.Pixels));
                    return Solid();
                });
            }
            return Bank.GetOrAdd("color/" + id, Solid);
        }
        VoxelTexture Solid()
        {
            var c = BlockColors.Get(id);
            return VoxelTexture.Solid((c.R << 16) | (c.G << 8) | c.B);
        }
        // Before the flattening the model was named grass and these files lived under blocks/.
        if (id == "grass_block" && model == null && assets.TryGetTextureEntry("block/grass_top", out _))
        {
            bool snowy = state.Properties?.Contains("snowy=true", StringComparison.Ordinal) == true;
            var mask = !snowy && assets.TryGetTextureEntry("block/grass_side_overlay", out _) ? Tile("block/grass_side_overlay") : null;
            return new(state, Tile("block/grass_top"), Tile("block/dirt"), Tile(snowy ? "block/grass_side_snowed" : "block/grass_side"), sideOverlay: mask);
        }
        // Vanilla grass uses two coplanar side faces. Treat it as a solid cube and
        // composite the transparent, biome-tinted fringe over the untinted dirt.
        if (id == "grass_block" && model is { Quads.Count: 10 } &&
            model.Quads.FirstOrDefault(q => q.Cull == "up") is { } cap &&
            model.Quads.FirstOrDefault(q => q.Cull == "down") is { } dirt &&
            model.Quads.FirstOrDefault(q => q.Cull == "north" && !q.Tinted) is { } wall &&
            model.Quads.FirstOrDefault(q => q.Cull == "north" && q.Tinted) is { } fringe &&
            model.Quads.Count(q => q.Texture == wall.Texture) == 4 &&
            model.Quads.Count(q => q.Texture == fringe.Texture) == 4)
        {
            var overlay = assets.TryGetTextureEntry(fringe.Texture, out _) ? Tile(fringe.Texture) : null;
            return new(state, Tile(cap.Texture), Tile(dirt.Texture), Tile(wall.Texture), sideOverlay: overlay);
        }
        bool opaque = SchematicViewer3D.RayOpaque(id, state.Properties, model);
        if (model is { UseFastPath: true })
            return new(state, Tile(model.TopTexture), Tile(model.BottomTexture), Tile(model.SideTexture), opaque: opaque);
        if (model is { Quads.Count: > 0 } && id is not ("water" or "lava" or "bubble_column"))
        {
            var triangles = new List<RayTriangle>(model.Quads.Count * 2);
            foreach (var q in model.Quads)
            {
                var tex = Tile(q.Texture);
                var uv = q.Uv;
                opaque &= tex.Opaque;
                triangles.Add(new(P(q.P0), P(q.P1), P(q.P2), UV(uv[0]), UV(uv[1]), UV(uv[2]), tex, q.Tinted));
                triangles.Add(new(P(q.P0), P(q.P2), P(q.P3), UV(uv[0]), UV(uv[2]), UV(uv[3]), tex, q.Tinted));
            }
            return new(state, triangles[0].Texture, triangles: triangles.ToArray(), opaque: opaque);
        }
        string? top = null, bottom = null, side = null;
        if (atlas != null)
        {
            var faces = atlas.GetLegacyFaces(state.Name);
            (top, bottom, side) = (faces[0], faces[1], faces[2]);
        }
        else
        {
            var list = TextureAtlas.Candidates(id);
            side = TextureAtlas.Find(assets, list, ["_side", "_front", ""]);
            top = TextureAtlas.Find(assets, list, ["_top", ""]) ?? side;
            bottom = TextureAtlas.Find(assets, list, ["_bottom", ""]) ?? side;
        }
        var a = Tile(top); var b = Tile(bottom); var c = Tile(side);
        var shaped = SchematicViewer3D.RayFallback(state, a, b, c);
        return new(state, a, b, c, shaped, opaque);
    }
    static Vector2 UV(Point point)
    {
        var p = TextureAtlas.NormalizeModelUv(point);
        return new((float)p.X, (float)p.Y);
    }
    internal static Vector3 P(Point3D p) => new((float)p.X, (float)p.Y, (float)p.Z);
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (atlas == null) assets.Dispose();
            materials.Clear();
        }
    }
}
