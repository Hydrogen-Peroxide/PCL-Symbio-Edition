// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using PCLLF.WorldPreview.Core;
using PCLLF.WorldPreview.Core.VoxelEngine;

namespace PCLLF.WorldPreview.Wpf;

public sealed partial class HybridMapViewport
{
    sealed record Flight(long Start, double X, double Z, double Scale, double ToX, double ToZ, double ToScale, double Heading, bool North);
    Flight? flight;
    public void FlyTo(double x, double z, double scale, bool north = false)
    {
        if (disposed) return;
        scale = Math.Clamp(scale, .03, 64);
        if (!Animations || sleeping || !IsLoaded)
        {
            if (x != camera.X || z != camera.Z) cameraGround = ground = null;
            if (north) camera.Turn(0);
            camera.Move(x, z, scale);
            Schedule();
            return;
        }
        flight = new(Stopwatch.GetTimestamp(), camera.X, camera.Z, Scale, x, z, scale, camera.Yaw, north);
        move.Start();
    }
    public void North() => FlyTo(camera.X, camera.Z, Scale, true);
    public void Zoom(int steps)
    {
        flight = null;
        camera.Zoom(Math.Pow(HybridMapCamera.ZoomStep, -steps), 0, 0);
        Schedule();
    }
    public void Focus3D()
    {
        if (Mode == WorldCameraMode.Plan) camera.Select(WorldCameraMode.ThreeD);
        FlyTo(Selection?.X ?? X, Selection?.Z ?? Z, Math.Min(.35, Scale));
    }
    public void ResetHeading(double degrees) { camera.Turn(degrees); Schedule(); }
    void MoveTick(object? sender, EventArgs e)
    {
        if (disposed || sleeping) { move.Stop(); return; }
        if (flight is { } f)
        {
            double t = Math.Min(1, Stopwatch.GetElapsedTime(f.Start).TotalMilliseconds / 350);
            double k = 1 - Math.Pow(1 - t, 3);
            camera.Move(f.X + (f.ToX - f.X) * k, f.Z + (f.ToZ - f.Z) * k,
                Math.Exp(Math.Log(f.Scale) * (1 - k) + Math.Log(f.ToScale) * k));
            if (f.North) camera.Turn(f.Heading * (1 - k));
            if (t == 1)
            {
                if (f.X != f.ToX || f.Z != f.ToZ) cameraGround = ground = null;
                flight = null;
            }
        }
        else if (pressed.Count != 0 && Mode == WorldCameraMode.Free)
        {
            int Axis(Key a, Key b) => (pressed.Contains(a) ? 1 : 0) - (pressed.Contains(b) ? 1 : 0);
            double dt = Math.Min(.06, Stopwatch.GetElapsedTime(lastMove).TotalSeconds);
            double speed = dt * Math.Clamp(Scale * 160, 6, 220) * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 3 : 1);
            cameraGround ??= ground ?? 64;
            camera.Fly(Axis(Key.D, Key.A) * speed, Axis(Key.W, Key.S) * speed, Axis(Key.E, Key.Q) * speed);
        }
        lastMove = Stopwatch.GetTimestamp();
        if (flight == null && pressed.Count == 0) move.Stop();
        Schedule();
    }
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right)) return;
        Focus();
        flight = null;
        start = mouse = e.GetPosition(this);
        drag = start;
        moved = false;
        rotating = Is3D && (Mode == WorldCameraMode.Free ? e.ChangedButton == MouseButton.Left :
            e.ChangedButton == MouseButton.Right || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        CaptureMouse();
        e.Handled = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        mouse = e.GetPosition(this);
        if (disposed) return;
        if (drag is Point previous)
        {
            if (!moved && (mouse - start).Length < 3) return;
            moved = true;
            var delta = mouse - previous;
            if (Is3D) cameraGround ??= ground ?? 64;
            if (rotating) camera.Look(camera.Yaw - delta.X * .38, delta.Y * .32, ActualWidth);
            else camera.Pan(-delta.X, -delta.Y);
            drag = mouse;
            Schedule();
        }
        else if (!sleeping && !probeRunning) probe.Start();
    }
    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (drag == null) return;
        drag = null;
        ReleaseMouseCapture();
        if (!moved && e.ChangedButton == MouseButton.Left)
        {
            var point = e.GetPosition(this);
            var (x, z, y, name) = PointAt(point);
            if (y.HasValue) SetSelection(new(x, y.Value, z, name ?? "选中位置"));
            else SelectSurface(x, z, name ?? "选中位置");
        }
        e.Handled = true;
    }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (disposed) return;
        flight = null;
        var p = e.GetPosition(this);
        camera.Zoom(Math.Pow(HybridMapCamera.ZoomStep, -e.Delta / 120d), p.X - ActualWidth / 2, p.Y - ActualHeight / 2);
        Schedule();
        e.Handled = true;
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.N) North();
        else if (e.Key == Key.PageUp || e.Key == Key.PageDown)
            SliceRequested?.Invoke(Math.Clamp(Slice + (e.Key == Key.PageUp ? 10 : -10), Limits.Min, Limits.Max));
        else if (e.Key == Key.Escape && Selection != null) SetSelection(null);
        else if (Mode == WorldCameraMode.Free && e.Key is Key.W or Key.A or Key.S or Key.D or Key.Q or Key.E)
        {
            flight = null;
            if (pressed.Count == 0) lastMove = Stopwatch.GetTimestamp();
            pressed.Add(e.Key);
            move.Start();
        }
        else return;
        e.Handled = true;
    }
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (pressed.Remove(e.Key)) e.Handled = true;
    }

    (int X, int Z, int? Y, string? Name) PointAt(Point point)
    {
        foreach (var (location, pin) in targets) if ((location - point).Length <= 9)
            return (pin.X, pin.Z, pin.Y, pin.Name);
        if (Is3D && Frame?.View is { } view)
        {
            var hit = VoxelRayRenderer.Pick(view.Volume, view.Camera, (float)(point.X / ActualWidth), (float)(point.Y / ActualHeight));
            if (hit.HasValue)
            {
                var h = hit.Value;
                var volume = (ChunkedVoxelVolume)view.Volume;
                return (volume.OriginX + h.X, volume.OriginZ + h.Z, h.Y, BiomeKey.Short(h.Material.State.Name));
            }
        }
        var (x, z) = camera.Ground(point.X - ActualWidth * .5, point.Y - ActualHeight * .5);
        return ((int)Math.Floor(x), (int)Math.Floor(z), null, null);
    }

    WorldPointProbe? ProbeBlock(WorldDimension dimension, int x, int z, int ceiling, bool threeD)
    {
        var slot = threeD ? chunks?.Get(new(dimension, x >> 4, z >> 4)) : null;
        if (slot == null || slot.Fidelity != ChunkFidelity.FullBlocks) return source.ProbePoint(dimension, x, z, ceiling);
        var point = slot.Data.Top(x, z, ceiling);
        return new(point.Block.Air ? "minecraft:air" : point.Block.Name,
            slot.Data.BiomeAt(x, point.Block.Air ? ceiling : point.Y, z), point.Block.Air ? null : point.Y);
    }
    public async void SelectSurface(int x, int z, string name)
    {
        var dim = Dimension;
        var point = new MapSelection(x, GroundY, z, name);
        int ceiling = Slice;
        bool threeD = Is3D;
        SetSelection(point);
        try
        {
            var hit = await Task.Run(() => ProbeBlock(dim, x, z, ceiling, threeD));
            if (!disposed && Dimension == dim && Selection == point && hit?.Height is int y) SetSelection(point with { Y = y + 1 });
        }
        catch (Exception) { /* a selection is still useful outside the explored terrain */ }
    }
    async void Probe(object? sender, EventArgs args)
    {
        probe.Stop();
        if (disposed || sleeping || probeRunning || drag.HasValue || ActualWidth <= 0 || ActualHeight <= 0) return;
        long now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(lastProbe).TotalMilliseconds < 65) { probe.Start(); return; }
        lastProbe = now;
        int r = revision;
        var p = IsMouseOver ? mouse : new Point(ActualWidth * .5, ActualHeight * .5);
        var (x, z, y, label) = IsMouseOver ? PointAt(p) : (X, Z, (int?)null, (string?)null);
        int ceiling = y ?? Slice;
        var dim = Dimension;
        bool threeD = Is3D;
        probeRunning = true;
        try
        {
            var (result, translated) = await Task.Run(() =>
            {
                var hit = ProbeBlock(dim, x, z, ceiling, threeD);
                string? title = hit is { Block.Length: > 0 } item && chunks?.ClientJar is { } file ?
                    SchematicKit.BlockNames.Get(item.Block, file) : null;
                return (hit, title);
            });
            if (r != revision || disposed) return;
            int? level = y ?? result?.Height;
            string block = result is { } data ? BiomeKey.Short(data.Block) : "";
            var biome = result is { } sample ? BiomeKey.Short(sample.Biome) : "";
            var title = translated ?? block;
            string detail = label == null || label == block ? title : label + "  " + title;
            if (BiomeLegend?.TryGetValue(BiomeKey.Of(biome), out var display) == true && display != biome)
                biome = display + " (" + biome + ")";
            Coordinates?.Invoke($"X {x}   Y {level?.ToString() ?? "—"}   Z {z}    {detail}  {biome}".TrimEnd());
        }
        catch (Exception) { if (!disposed && r == revision) Coordinates?.Invoke($"X {x}   Z {z}"); }
        finally
        {
            probeRunning = false;
            if (!disposed && !sleeping && IsLoaded && (r != revision || IsMouseOver && (mouse - p).Length > 2)) probe.Start();
        }
    }
}
