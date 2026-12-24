// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows;
using System.Windows.Controls;
using PCLLF.WorldPreview.Core.VoxelEngine;

namespace SchematicKit;

public sealed record VoxelSceneFrame(IVoxelVolume Volume, FrameView Camera, IVoxelBackground? Background, VoxelQuality Quality);
public sealed record PresentedFrame(VoxelSceneFrame View, ImageSource Image, bool Sharp);

/// <summary>Coalesce pending requests, keep the last complete moving frame, cancel stale detail passes.</summary>
public class VoxelPreviewSurface : Image, IDisposable
{
    public VoxelPreviewSurface()
    {
        Stretch = Stretch.Fill;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        Unloaded += (_, _) => ReleaseSurface();
    }
    // The host sets the viewport size. Before the first 3D frame the shared surface can already
    // display map tiles and accept input, even though the inherited Image.Source is still null.
    protected override Size MeasureOverride(Size available) => new(0, 0);
    protected override Size ArrangeOverride(Size finalSize) => finalSize;
    CancellationTokenSource? render;
    VoxelSceneFrame? next;
    bool disposed, busy, refining;
    double msPerPixel;
    int generation;
    IVoxelFrameRenderer backend = VoxelRayRenderer.Shared;
    public IVoxelFrameRenderer Renderer
    {
        get => backend;
        set
        {
            if (ReferenceEquals(value, backend)) return;
            Reset();
            (backend as IDisposable)?.Dispose();
            backend = value;
        }
    }
    public bool IsRendering => busy;
    public bool LightingEnabled { get; set; } = true;
    public bool SmoothLightingEnabled { get; set; } = true;
    public long PresentedCount { get; private set; }
    public double MotionFloor { get; init; } = .7;
    public double MinimumMovingWidth { get; init; } = 640;
    public void ReleaseSurface()
    {
        Reset();
        (backend as IDisposable)?.Dispose();
        backend = VoxelRayRenderer.Shared;
    }
    void Display(VoxelSceneFrame scene, ImageSource image, bool sharp)
    {
        Frame = new(scene, image, sharp);
        Source = image;
        PresentedCount++;
        Presented?.Invoke();
    }
    public void CancelPending()
    {
        generation++;
        next = null;
        render?.Cancel();
    }
    public PresentedFrame? Frame { get; private set; }
    public event Action? Presented;
    public event Action<string>? Error;
    public void Submit(VoxelSceneFrame frame)
    {
        if (disposed) return;
        next = frame with { Quality = frame.Quality with {
            Shadows = frame.Quality.Shadows && LightingEnabled,
            AmbientOcclusion = frame.Quality.AmbientOcclusion && SmoothLightingEnabled
        } };
        if (refining) render?.Cancel();
        if (!busy) Run();
    }
    public void Reset()
    {
        CancelPending();
        Frame = null;
        Source = null;
    }
    async void Run()
    {
        busy = true;
        try
        {
            while (next is { } request && !disposed)
            {
                int version = generation;
                next = null;
                using var job = new CancellationTokenSource();
                render = job;
                try
                {
                    var view = request.Camera;
                    var renderer = Renderer;
                    if (renderer is IWpfVoxelRenderer { Enabled: true } gpu)
                    {
                        var image = await gpu.PresentAsync(request.Volume, view, request.Quality, request.Background, job.Token);
                        if (disposed || generation != version) continue;
                        if (image != null)
                        {
                            Display(request, image, true);
                            continue;
                        }
                        renderer = VoxelRayRenderer.Shared;
                    }
                    double pixels = view.Width * (double)view.Height;
                    double motion = Math.Clamp(msPerPixel > 0 ? Math.Sqrt(35 / (pixels * msPerPixel)) : .74,
                        Math.Clamp(MinimumMovingWidth / Math.Max(view.Width, view.Height), MotionFloor, 1), 1);
                    BitmapSource Draw(double scale, VoxelQuality quality)
                    {
                        var frame = renderer.Render(request.Volume, view, scale, quality, request.Background, job.Token);
                        job.Token.ThrowIfCancellationRequested();
                        var image = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Pbgra32, null, frame.Pixels, frame.Width * 4);
                        image.Freeze();
                        return image;
                    }
                    long start = Stopwatch.GetTimestamp();
                    // Keep the saved light field while moving, otherwise caves flash bright on each drag.
                    var moving = request.Quality with { Shadows = false };
                    var quick = await Task.Run(() => Draw(motion, moving));
                    if (disposed || generation != version) continue;
                    double speed = Stopwatch.GetElapsedTime(start).TotalMilliseconds / (quick.PixelWidth * (double)quick.PixelHeight);
                    msPerPixel = msPerPixel == 0 ? speed : msPerPixel * .7 + speed * .3;
                    bool complete = motion == 1 && request.Quality == moving;
                    Display(request, quick, complete);
                    if (complete) continue;
                    if (next != null || generation != version) continue;
                    refining = true;
                    await Task.Delay(55, job.Token);
                    var sharp = await Task.Run(() => Draw(1, request.Quality));
                    if (disposed || generation != version || next != null) continue;
                    Display(request, sharp, true);
                }
                catch (OperationCanceledException) when (job.IsCancellationRequested) { }
                catch (Exception ex) { if (!disposed) Error?.Invoke(ex.GetBaseException().Message); }
                finally { render = null; refining = false; }
            }
        }
        finally { busy = false; }
    }
    public virtual void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ReleaseSurface();
        Presented = null;
        Error = null;
    }
}
