// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;
using System.Runtime.CompilerServices;

namespace PCLLF.WorldPreview.Core.VoxelEngine;

internal static class VoxelLighting
{
    internal static readonly Vector3 Sun = Vector3.Normalize(new(.45f, .82f, .35f));
    static readonly Vector3 InverseSun = Vector3.One / Sun;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Light(IVoxelVolume volume, int x, int y, int z)
    {
        if (volume is not ChunkedVoxelVolume { HasLight: true } world) return 1;
        int level = world.Column(x, z)?.LightAt(x, y, z) ?? 15;
        return .22f + .052f * level;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Sample(IVoxelVolume volume, int x, int y, int z, int top)
    {
        if (y > top || !volume.Bounds.Contains(x, y, z)) return 1;
        if (volume.At(x, y, z, out _)?.Opaque == true) return -1;
        return Light(volume, x, y, z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Corner(float center, float a, float b, float diagonal)
    {
        // Opaque neighbours contribute occlusion, not the zero light inside a wall.
        // Two meeting walls also hide the diagonal from this vertex.
        if (a < 0 && b < 0) return center * .4f;
        int blocked = (a < 0 ? 1 : 0) + (b < 0 ? 1 : 0) + (diagonal < 0 ? 1 : 0);
        float sum = center + Math.Max(0, a) + Math.Max(0, b) + Math.Max(0, diagonal);
        return sum * (1 - .2f * blocked) / (4 - blocked);
    }

    internal static float Ambient(IVoxelVolume volume, int x, int y, int z, int face, int sign, Vector3 p, int top)
    {
        int ax = face == 0 ? 0 : 1, az = face == 0 ? 1 : 0, by = face == 1 ? 0 : 1, bz = face == 1 ? 1 : 0;
        if (face == 0) x += sign;
        else if (face == 1) y += sign;
        else z += sign;
        if (y > top) return 1;
        float center = Light(volume, x, y, z);
        float u = face == 0 ? p.Z : p.X, v = face == 1 ? p.Z : p.Y;
        float l = Sample(volume, x - ax, y, z - az, top), r = Sample(volume, x + ax, y, z + az, top);
        float a = Sample(volume, x, y - by, z - bz, top), b = Sample(volume, x, y + by, z + bz, top);
        float la = Corner(center, l, a, Sample(volume, x - ax, y - by, z - az - bz, top));
        float ra = Corner(center, r, a, Sample(volume, x + ax, y - by, z + az - bz, top));
        float lb = Corner(center, l, b, Sample(volume, x - ax, y + by, z - az + bz, top));
        float rb = Corner(center, r, b, Sample(volume, x + ax, y + by, z + az + bz, top));
        return (la + (ra - la) * u) * (1 - v) + (lb + (rb - lb) * u) * v;
    }

    internal static bool Shadow(IVoxelVolume v, int x, int y, int z, Vector3 local, int top)
    {
        // DDA starts just beyond the hit surface. Ignore the starting voxel for partial models.
        float tx = (1 - local.X) * InverseSun.X, ty = (1 - local.Y) * InverseSun.Y, tz = (1 - local.Z) * InverseSun.Z;
        for (int i = 0; i < 20; i++)
        {
            if (tx <= ty && tx <= tz) { x++; tx += InverseSun.X; }
            else if (ty <= tz) { y++; ty += InverseSun.Y; }
            else { z++; tz += InverseSun.Z; }
            if (y > top || !v.Bounds.Contains(x, y, z)) break;
            if (v.At(x, y, z, out _)?.Opaque == true) return true;
        }
        return false;
    }

    public static int BaseColour(VoxelTint tint, string biome)
    {
        ReadOnlySpan<char> name = biome.AsSpan();
        if (name.StartsWith("minecraft:")) name = name[10..];
        return tint switch
        {
            VoxelTint.Water => name switch
            {
                "warm_ocean" => 0x38c8bd,
                "lukewarm_ocean" or "deep_lukewarm_ocean" => 0x439be3,
                "frozen_ocean" or "cold_ocean" or "deep_frozen_ocean" or "deep_cold_ocean" => 0x405bc2,
                "swamp" or "mangrove_swamp" => 0x597c64,
                _ => 0x4075c8
            },
            _ => name switch
            {
                "desert" or "savanna" or "savanna_plateau" => 0xb8ae65,
                "badlands" or "wooded_badlands" => 0x998149,
                "swamp" or "mangrove_swamp" => 0x65804a,
                "snowy_plains" or "snowy_taiga" or "taiga" => 0x80a188,
                "jungle" or "bamboo_jungle" => 0x57b82f,
                "cherry_grove" => 0x9ed572,
                "pale_garden" => 0x8a9381,
                _ => tint == VoxelTint.Foliage ? 0x589338 : 0x86b75b
            }
        };
    }
    public static int BiomeColour(int rgb, VoxelTint tint, string biome)
    {
        int target = BaseColour(tint, biome);
        int intensity = Math.Max((rgb >> 16) & 255, Math.Max((rgb >> 8) & 255, rgb & 255));
        int l = Math.Clamp(72 + intensity, 100, 283);
        static int Mul(int color, int shift, int gain) => Math.Min(255, ((color >> shift) & 255) * gain >> 8) << shift;
        return Mul(target, 16, l) | Mul(target, 8, l) | Mul(target, 0, l);
    }
}
