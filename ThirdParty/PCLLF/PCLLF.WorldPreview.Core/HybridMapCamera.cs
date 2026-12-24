// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;
using PCLLF.WorldPreview.Core.VoxelEngine;
namespace PCLLF.WorldPreview.Core;

public enum WorldCameraMode { Auto, Plan, ThreeD, Free }
public sealed class HybridMapCamera
{
    public const double Enter3D = .45, Exit3D = .65, ZoomStep = 1.35;
    public double X { get; private set; }
    public double Z { get; private set; }
    public double BlocksPerPixel { get; private set; } = 1;
    public WorldCameraMode Mode { get; private set; }
    public bool Is3D => Mode switch { WorldCameraMode.Plan => false, WorldCameraMode.Auto => auto3D, _ => true };
    public int StepsTo3D => Math.Max(0, (int)Math.Ceiling(Math.Log(BlocksPerPixel / Enter3D, ZoomStep)));
    public double Yaw { get; private set; }
    public double ElevationOffset { get; private set; }
    public double Pitch => !Is3D ? 90 : Mode == WorldCameraMode.Free ? freePitch :
        BlocksPerPixel >= .25 ? 58 + 26 * Math.Clamp((BlocksPerPixel - .25) / .2, 0, 1) :
        44 + 14 * Math.Clamp((BlocksPerPixel - .12) / .13, 0, 1);
    bool auto3D;
    double freePitch = 55, entryPitch = 55;
    public void Select(WorldCameraMode mode)
    {
        if (mode == WorldCameraMode.Free && Mode != mode) entryPitch = freePitch = Math.Min(75, Pitch);
        if (mode != WorldCameraMode.Free) ElevationOffset = 0;
        Mode = mode;
    }
    public void Turn(double yaw, double pitch = 0)
    {
        Yaw = Math.IEEERemainder(yaw, 360);
        freePitch = Math.Clamp(freePitch + pitch, 5, 89);
    }
    // Orbit mode turns around the subject. In free flight the mouse turns around
    // the eye instead, so the center of the streamed volume must move with the view.
    public void Look(double yaw, double pitchDelta, double width)
    {
        var before = Forward();
        Turn(yaw, pitchDelta);
        if (Mode != WorldCameraMode.Free) return;
        var shift = (Forward() - before) * Distance(width);
        Move(X + shift.X, Z + shift.Z, BlocksPerPixel);
    }

    float Distance(double width) => MathF.Max(1, (float)(width * BlocksPerPixel * .5) / .42f);
    Vector3 Forward()
    {
        var (sy, cy) = MathF.SinCos((float)(Yaw * Math.PI / 180));
        var (sp, cp) = MathF.SinCos((float)(Pitch * Math.PI / 180));
        return new(sy * cp, -sp, -cy * cp);
    }
    public void Move(double x, double z, double scale)
    {
        X = Math.Clamp(x, -29999984, 29999984);
        Z = Math.Clamp(z, -29999984, 29999984);
        BlocksPerPixel = Math.Clamp(scale, .03, 64);
        auto3D = auto3D ? BlocksPerPixel < Exit3D : BlocksPerPixel <= Enter3D;
    }
    public void Zoom(double factor, double dx, double dy)
    {
        var before = Ground(dx, dy);
        Move(X, Z, BlocksPerPixel * factor);
        var after = Ground(dx, dy);
        Move(X + before.X - after.X, Z + before.Z - after.Z, BlocksPerPixel);
    }
    public void Pan(double dx, double dy)
    {
        var p = Ground(dx, dy);
        Move(p.X, p.Z, BlocksPerPixel);
    }
    public void Fly(double right, double forward, double up)
    {
        var (sin, cos) = Math.SinCos(Yaw * Math.PI / 180);
        Move(X + right * cos + forward * sin, Z + right * sin - forward * cos, BlocksPerPixel);
        ElevationOffset = Math.Clamp(ElevationOffset + up, -348, 348);
    }
    public void ResetOrbit() { Yaw = 0; entryPitch = freePitch = 55; ElevationOffset = 0; }
    public (double X, double Z) Ground(double dx, double dy)
    {
        double pitch = Pitch * Math.PI / 180;
        var (sin, cos) = Math.SinCos(Is3D ? Yaw * Math.PI / 180 : 0);
        double rx = dx * BlocksPerPixel, rz = dy * BlocksPerPixel / Math.Sin(pitch);
        return (X + rx * cos - rz * sin, Z + rx * sin + rz * cos);
    }
    public FrameView Frame(int originX, int originZ, double ground, int top, double width, double height, double dpi)
    {
        var (sy, cy) = MathF.SinCos((float)(Yaw * Math.PI / 180));
        var center = new Vector3((float)(X - originX), (float)(ground + ElevationOffset), (float)(Z - originZ));
        var forward = Forward();
        var right = new Vector3(cy, 0, sy);
        var up = Vector3.Cross(right, forward);
        bool ortho = Mode != WorldCameraMode.Free;
        float half = (float)(width * BlocksPerPixel * .5);
        float distance = ortho ? 480 : Distance(width);
        float extent = ortho ? half : half / distance;
        var eye = center - forward * distance;
        if (!ortho) eye.Y = center.Y + MathF.Sin((float)(entryPitch * Math.PI / 180)) * distance;
        return new(eye, forward, right * extent, up * (extent * (float)(height / width)),
            Math.Max(1, (int)Math.Round(width * dpi)), Math.Max(1, (int)Math.Round(height * dpi)), top, .01f, ortho);
    }
    public static (double U, double V)? Project(FrameView frame, Vector3 position)
    {
        var offset = position - frame.Eye;
        float depth = frame.Orthographic ? 1 : Vector3.Dot(offset, frame.Forward);
        if (depth < frame.Near) return null;
        return (.5 + .5 * Vector3.Dot(offset, frame.Right) / (frame.Right.LengthSquared() * depth),
                .5 - .5 * Vector3.Dot(offset, frame.Up) / (frame.Up.LengthSquared() * depth));
    }
}
