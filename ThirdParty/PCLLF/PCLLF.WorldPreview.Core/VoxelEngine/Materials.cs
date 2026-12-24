// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;
using System.Runtime.CompilerServices;
namespace PCLLF.WorldPreview.Core.VoxelEngine;

/// <summary>Immutable 16×16 BGRA sprite. Independent mip chains prevent adjacent sprite bleed.</summary>
public sealed class VoxelTexture
{
    internal static readonly int[] Offsets = [0, 256, 320, 336, 340];
    internal readonly int[] Pixels = new int[341];
    public bool Opaque { get; }
    public VoxelTexture(ReadOnlySpan<int> pixels)
    {
        if (pixels.Length != 256) throw new ArgumentException(nameof(pixels));
        pixels.CopyTo(Pixels);
        Opaque = true;
        foreach (int c in pixels) if ((uint)c >> 24 != 255) { Opaque = false; break; }
        for (int level = 1; level < 5; level++)
        {
            int n = 16 >> level;
            for (int y = 0; y < n; y++) for (int x = 0; x < n; x++)
            {
                int i = Offsets[level - 1] + 4 * y * n + 2 * x;
                Pixels[Offsets[level] + y * n + x] = Average(Pixels[i], Pixels[i + 1], Pixels[i + 2 * n], Pixels[i + 2 * n + 1]);
            }
        }
    }
    public static VoxelTexture Solid(int rgb)
    {
        Span<int> pixels = stackalloc int[256];
        pixels.Fill(rgb | unchecked((int)0xff000000));
        return new(pixels);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Sample(float u, float v, int mip)
    {
        int n = 16 >> mip;
        return Pixels[Offsets[mip] + Math.Clamp((int)(v * n), 0, n - 1) * n + Math.Clamp((int)(u * n), 0, n - 1)];
    }
    static int Average(int a, int b, int c, int d)
    {
        int aa = (int)((uint)a >> 24), ab = (int)((uint)b >> 24), ac = (int)((uint)c >> 24), ad = (int)((uint)d >> 24);
        int sum = aa + ab + ac + ad;
        if (sum == 0) return 0;
        int Channel(int shift) => (((a >> shift) & 255) * aa + ((b >> shift) & 255) * ab + ((c >> shift) & 255) * ac + ((d >> shift) & 255) * ad) / sum;
        return ((sum / 4) << 24) | (Channel(16) << 16) | (Channel(8) << 8) | Channel(0);
    }
}

/// <summary>Append-only. Materials keep stable tile references while other chunks arrive.</summary>
public sealed class VoxelTextureBank
{
    readonly Dictionary<string, VoxelTexture> tiles = new(StringComparer.Ordinal);
    readonly Lock gate = new();
    public int Count { get { lock (gate) return tiles.Count; } }
    public long Bytes => Count * 341L * 4;
    public VoxelTexture GetOrAdd(string key, Func<VoxelTexture> create)
    {
        lock (gate)
        {
            if (tiles.TryGetValue(key, out var old)) return old;
            if (tiles.Count >= 16384) return tiles.Values.First();
            return tiles[key] = create();
        }
    }
}

public readonly struct RayTriangle
{
    public readonly Vector3 A, Normal, AlongU, AlongV;
    public readonly Vector2 Uv, U, V;
    public readonly VoxelTexture Texture;
    public readonly float Light;
    public readonly bool Tinted;
    public RayTriangle(Vector3 a, Vector3 b, Vector3 c, Vector2 ta, Vector2 tb, Vector2 tc, VoxelTexture texture, bool tinted = true)
    {
        Tinted = tinted;
        A = a; Texture = texture;
        Uv = ta; U = tb - ta; V = tc - ta;
        var ab = b - a; var ac = c - a;
        Normal = Vector3.Cross(ab, ac);
        float d = Normal.LengthSquared();
        float inverse = d < 1e-20f ? 0 : 1 / d;
        AlongU = Vector3.Cross(ac, Normal) * inverse;
        AlongV = Vector3.Cross(Normal, ab) * inverse;
        var n = Vector3.Abs(Normal);
        Light = n.Y >= Math.Max(n.X, n.Z) ? 1 : n.X > n.Z ? .78f : .88f;
    }
}
public enum VoxelTint : byte { None, Grass, Foliage, Water }

public sealed class VoxelMaterial
{
    public WorldBlock State { get; }
    public VoxelTexture Top { get; }
    public VoxelTexture Bottom { get; }
    public VoxelTexture Side { get; }
    public VoxelTexture? SideOverlay { get; }
    public bool TintTopOnly { get; }
    public RayTriangle[] Triangles { get; }
    public bool Opaque { get; }
    public bool Emits { get; }
    public bool Water => Tint == VoxelTint.Water;
    public VoxelTint Tint { get; }
    public VoxelMaterial(WorldBlock state, VoxelTexture top, VoxelTexture? bottom = null, VoxelTexture? side = null,
        RayTriangle[]? triangles = null, bool opaque = true, VoxelTexture? sideOverlay = null)
    {
        State = state;
        Top = top; Bottom = bottom ?? top; Side = side ?? top;
        SideOverlay = sideOverlay;
        Triangles = triangles ?? [];
        var name = BiomeKey.Short(state.Name);
        TintTopOnly = name == "grass_block";
        Tint = state.Water || name == "water" ? VoxelTint.Water :
            name is "oak_leaves" or "dark_oak_leaves" or "jungle_leaves" or "acacia_leaves" or "mangrove_leaves" or "vine" ? VoxelTint.Foliage :
            name is "grass_block" or "short_grass" or "grass" or "tall_grass" or "fern" or "large_fern" or
                "sugar_cane" or "pink_petals" or "wildflowers" or "bush" or "potted_fern" ? VoxelTint.Grass : VoxelTint.None;
        Opaque = opaque && !Water && top.Opaque && Bottom.Opaque && Side.Opaque;
        bool lit = state.Properties?.Contains("lit=true", StringComparison.Ordinal) is true;
        Emits = name is "lava" or "glowstone" or "sea_lantern" or "shroomlight" or "lantern" or "soul_lantern" or
            "fire" or "soul_fire" or "torch" or "wall_torch" or "soul_torch" or "soul_wall_torch" or "end_rod" or
            "magma_block" or "glow_lichen" or "beacon" or "jack_o_lantern" or "ochre_froglight" or
            "pearlescent_froglight" or "verdant_froglight" || lit;
    }
}

public interface IVoxelMaterials
{
    VoxelMaterial? Resolve(WorldBlock block);
}

public sealed class FlatVoxelMaterials : IVoxelMaterials
{
    readonly Dictionary<WorldBlock, VoxelMaterial> materials = [];
    public VoxelMaterial? Resolve(WorldBlock block)
    {
        if (block.Air) return null;
        lock (materials)
        {
            if (!materials.TryGetValue(block, out var value))
                materials[block] = value = new(block, VoxelTexture.Solid(SaveWorldSource.Color(block, 2)));
            return value;
        }
    }
}
