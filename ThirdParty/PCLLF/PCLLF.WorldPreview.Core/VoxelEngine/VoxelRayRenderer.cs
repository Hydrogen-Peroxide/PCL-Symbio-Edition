// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;
using System.Runtime.CompilerServices;

namespace PCLLF.WorldPreview.Core.VoxelEngine;

/// <summary>Shared CPU tracer for streamable worlds and finite schematics. Output is premultiplied BGRA.</summary>
public sealed class VoxelRayRenderer : IVoxelFrameRenderer
{
    public static VoxelRayRenderer Shared { get; } = new();
    public static int Parallelism => Math.Clamp(Environment.ProcessorCount - 2, 2, 8);
    public VoxelFrame Render(IVoxelVolume volume, FrameView view, double scale, VoxelQuality quality,
        IVoxelBackground? background, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int w = Math.Max(1, (int)Math.Round(view.Width * scale)), h = Math.Max(1, (int)Math.Round(view.Height * scale));
        if ((long)w * h > 16777216) throw new ArgumentOutOfRangeException(nameof(scale));
        var pixels = new int[w * h];
        var settings = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Parallelism };
        float footprint = 2 * view.Right.Length() * 16 / view.Width;
        Parallel.For(0, h, settings, y =>
        {
            var dy = (1 - (2f * y + 1) / h) * view.Up;
            for (int x = 0; x < w; x++)
            {
                if ((x & 31) == 0) token.ThrowIfCancellationRequested();
                Vector3 delta = dy + ((2f * x + 1) / w - 1) * view.Right;
                pixels[y * w + x] = Trace(volume, view.Orthographic ? view.Eye + delta : view.Eye,
                    view.Orthographic ? view.Forward : view.Forward + delta, view.Top, view.Near,
                    footprint, view.Orthographic, quality, background, out _);
            }
        });
        return new(pixels, w, h);
    }
    public static VoxelHit? Pick(IVoxelVolume volume, FrameView view, float u, float v)
    {
        var (o, d) = view.Ray(u, v);
        Trace(volume, o, d, view.Top, view.Near, 0, view.Orthographic, VoxelQuality.Motion, null, out var hit);
        return hit;
    }
    public static int Trace(IVoxelVolume volume, Vector3 origin, Vector3 direction, int top, float near, float footprint,
        bool parallel, VoxelQuality quality, IVoxelBackground? background, out VoxelHit? hit)
    {
        hit = null;
        var b = volume.Bounds;
        float t = near, exit = float.PositiveInfinity;
        int face = 1;
        if (top < b.MinY || !Clip(origin.X, direction.X, b.MinX, b.MaxX + 1, 0, ref t, ref exit, ref face) ||
            !Clip(origin.Y, direction.Y, b.MinY, Math.Min(top, b.MaxY) + 1, 1, ref t, ref exit, ref face) ||
            !Clip(origin.Z, direction.Z, b.MinZ, b.MaxZ + 1, 2, ref t, ref exit, ref face)) return background?.Sample(origin, direction) ?? 0;
        Vector3 inverse = Vector3.One / direction;
        int alpha = 0, red = 0, green = 0, blue = 0;
        bool water = false;
        // Advance by cells, not a fixed ray stride. Empty bricks, octants and sections have aligned cell sizes.
        while (t < exit)
        {
            float bias = Math.Max(.00002f, MathF.Abs(t) * 2.5e-7f);
            var position = origin + direction * (t + bias);
            int x = (int)MathF.Floor(position.X), y = (int)MathF.Floor(position.Y), z = (int)MathF.Floor(position.Z);
            if (!b.Contains(x, y, z) || y > top) break;
            var mat = volume.At(x, y, z, out int size);
            float tx = Boundary(origin.X, inverse.X, x, size);
            float ty = Boundary(origin.Y, inverse.Y, y, size);
            float tz = Boundary(origin.Z, inverse.Z, z, size);
            float next = MathF.Min(tx, MathF.Min(ty, tz));
            if (mat != null)
            {
                int mip = BitOperations.Log2((uint)Math.Clamp(footprint * (parallel ? 1 : t), 1, 16));
                var p = position - new Vector3(x, y, z);
                int sign = (face == 0 ? direction.X : face == 1 ? direction.Y : direction.Z) > 0 ? -1 : 1;
                float light;
                // Sun points toward +X, +Y, +Z. A back-facing cube already has its
                // diffuse shade; a ray through its interior would shadow adjacent faces.
                bool facesSun = sign > 0;
                bool tintFace = !mat.TintTopOnly || (face == 1 && sign > 0);
                int sample = mat.Triangles.Length == 0
                    ? Cube(mat, face, sign, p, mip, out light)
                    : Model(mat.Triangles, ref p, direction, next - t, mip, out light, out facesSun, out tintFace);
                int opacity = (int)((uint)sample >> 24);
                if (opacity > 0)
                {
                    hit ??= new VoxelHit(x, y, z, mat, p + new Vector3(x, y, z));
                    if (mat.Water)
                    {
                        // Beer-Lambert transmittance, composited per cell. Oblique rays cross more water.
                        float length = MathF.Max(0, MathF.Min(next, exit) - t) * direction.Length();
                        float transmittance = MathF.Exp(-.145f * length) * (water ? 1 : .68f);
                        opacity = Math.Clamp((int)MathF.Round(255 * (1 - transmittance)), 1, 252);
                    }
                    if (mat.Tint != VoxelTint.None && (tintFace || mat.Water))
                        sample = VoxelLighting.BiomeColour(sample, mat.Tint, volume.BiomeAt(x, y, z));
                    if (mat.SideOverlay is { } fringe && face != 1)
                    {
                        float u = face == 0 ? (sign < 0 ? p.Z : 1 - p.Z) : (sign > 0 ? p.X : 1 - p.X);
                        int mask = fringe.Sample(u, 1 - p.Y, mip);
                        int coverage = (int)((uint)mask >> 24);
                        if (coverage > 0)
                        {
                            int grass = VoxelLighting.BiomeColour(mask, mat.Tint, volume.BiomeAt(x, y, z));
                            sample = Blend(sample, grass, coverage);
                        }
                    }
                    if (mat.Emits) light = 1;
                    else
                    {
                        if (quality.AmbientOcclusion)
                            light *= mat.Triangles.Length == 0 && !mat.Water
                                ? VoxelLighting.Ambient(volume, x, y, z, face, sign, p, top)
                                : VoxelLighting.Light(volume, x, y, z);
                        if (quality.Shadows && !mat.Water && facesSun)
                        {
                            // Undo the inward traversal bias on the hit axis before stepping toward the sun.
                            if (mat.Triangles.Length == 0) p[face] = 1;
                            if (VoxelLighting.Shadow(volume, x, y, z, p, top)) light *= .68f;
                        }
                    }
                    if (quality.SliceEdge && face == 1 && sign > 0 && y == top && top < b.MaxY &&
                        (p.X < .055f || p.X > .945f || p.Z < .055f || p.Z > .945f) && volume.At(x, y + 1, z, out _) != null) light *= 1.27f;
                    int weight = ((255 - alpha) * opacity + 127) / 255;
                    red += weight * Math.Min(255, (int)(((sample >> 16) & 255) * light));
                    green += weight * Math.Min(255, (int)(((sample >> 8) & 255) * light));
                    blue += weight * Math.Min(255, (int)((sample & 255) * light));
                    alpha += weight;
                    if (alpha >= 254) break;
                }
            }
            water = mat?.Water == true;
            face = tx <= ty && tx <= tz ? 0 : ty <= tz ? 1 : 2;
            t = next > t ? next : t + bias;
        }
        int result = (alpha << 24) | ((red / 255) << 16) | ((green / 255) << 8) | (blue / 255);
        if (background == null) return result;
        if (hit is not { } point) return background.Sample(origin, direction);
        float haze = background.Haze(point.Position);
        if (haze <= 0) return result;
        int sky = background.Sample(origin, direction);
        if (haze >= 1) return sky;
        if (sky == 0) return result;
        int Mix(int shift) => (int)(((result >> shift) & 255) * (1 - haze) + ((sky >> shift) & 255) * haze) << shift;
        return Mix(24) | Mix(16) | Mix(8) | Mix(0);
    }

    static bool Clip(float o, float d, int low, int high, int axis, ref float enter, ref float exit, ref int face)
    {
        if (MathF.Abs(d) < 1e-10f) return o >= low && o < high;
        float a = (low - o) / d, b = (high - o) / d;
        if (a > b) (a, b) = (b, a);
        if (a > enter) { enter = a; face = axis; }
        exit = MathF.Min(exit, b);
        return enter < exit;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Boundary(float o, float inverse, int cell, int step) => !float.IsFinite(inverse)
        ? float.PositiveInfinity : ((cell & -step) + (inverse > 0 ? step : 0) - o) * inverse;
    static int Cube(VoxelMaterial m, int face, int sign, Vector3 p, int mip, out float light)
    {
        switch (face)
        {
            case 0: light = .78f; return m.Side.Sample(sign < 0 ? p.Z : 1 - p.Z, 1 - p.Y, mip);
            case 1: light = sign > 0 ? 1 : .68f; return (sign > 0 ? m.Top : m.Bottom).Sample(p.X, sign > 0 ? p.Z : 1 - p.Z, mip);
            default: light = .88f; return m.Side.Sample(sign > 0 ? p.X : 1 - p.X, 1 - p.Y, mip);
        }
    }
    static int Blend(int a, int b, int coverage)
    {
        int Channel(int shift) => ((((a >> shift) & 255) * (255 - coverage) + ((b >> shift) & 255) * coverage + 127) / 255) << shift;
        return Channel(16) | Channel(8) | Channel(0);
    }
    static int Model(RayTriangle[] triangles, ref Vector3 p, Vector3 d, float limit, int mip, out float light, out bool facesSun, out bool tintFace)
    {
        facesSun = tintFace = false;
        float best = limit + .0005f;
        int pixel = 0;
        light = 1;
        foreach (ref readonly var tri in triangles.AsSpan())
        {
            float det = Vector3.Dot(d, tri.Normal);
            if (MathF.Abs(det) < 1e-9f) continue;
            var delta = p - tri.A;
            float hit = -Vector3.Dot(delta, tri.Normal) / det;
            if (hit < -.0005f || hit >= best) continue;
            var local = delta + hit * d;
            float u = Vector3.Dot(local, tri.AlongU);
            if (u < -.0001f || u > 1.0001f) continue;
            float v = Vector3.Dot(local, tri.AlongV);
            if (v < -.0001f || u + v > 1.0001f) continue;
            var uv = tri.Uv + u * tri.U + v * tri.V;
            int candidate = tri.Texture.Sample(uv.X, uv.Y, mip);
            if ((uint)candidate >> 24 == 0) continue;
            pixel = candidate; best = hit; light = tri.Light; tintFace = tri.Tinted;
            // Two-sided models may use either winding. Orient the hit normal toward the viewer.
            facesSun = Vector3.Dot(det < 0 ? tri.Normal : -tri.Normal, VoxelLighting.Sun) > 0;
        }
        if (pixel != 0) p += best * d;
        return pixel;
    }
}
