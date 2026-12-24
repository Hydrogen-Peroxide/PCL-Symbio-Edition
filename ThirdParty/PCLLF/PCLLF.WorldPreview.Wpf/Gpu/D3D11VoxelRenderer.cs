// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PCLLF.WorldPreview.Core.VoxelEngine;
using SchematicKit;
using Device = PCLLF.WorldPreview.Wpf.Gpu.D3D11Native.Device;

namespace PCLLF.WorldPreview.Wpf.Gpu;

/// <summary>Hardware via a D3D9Ex/D3D11 shared surface on the same adapter. All scene preparation
/// is off-dispatcher. The UI holds the image lock only for the copy and dirty rectangle.</summary>
public sealed class D3D11VoxelRenderer : IWpfVoxelRenderer
{
    readonly Lock gate = new();
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    GpuScene? scene;
    Device? device;
    D3DImage? image;
    volatile bool disposed, failed;
    int running;
    public bool Enabled => !disposed && !failed;
    public bool Presenting => image != null && Enabled;
    public string? LastFailure { get; private set; }
    public static IVoxelFrameRenderer Auto(bool forceCpu = false) => !forceCpu && OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64 && (RenderCapability.Tier >> 16) >= 2 &&
        Environment.GetEnvironmentVariable("PCLLF_MAP_FORCE_CPU") != "1" ?
            new D3D11VoxelRenderer() : VoxelRayRenderer.Shared;

    void Draw(IVoxelVolume source, FrameView view, int w, int h, VoxelQuality quality, IVoxelBackground? background, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (disposed) throw new OperationCanceledException(token);
        device ??= Device.Create();
        scene ??= new();
        scene.Draw(device, source, view, w, h, quality, background, token);
    }
    // Off-screen renders and parity checks can request a CPU-readable copy.
    public VoxelFrame Render(IVoxelVolume volume, FrameView view, double scale, VoxelQuality quality, IVoxelBackground? background, CancellationToken token)
    {
        if (Enabled)
        {
            int w = Math.Max(1, (int)Math.Round(view.Width * scale)), h = Math.Max(1, (int)Math.Round(view.Height * scale));
            try
            {
                lock (gate)
                {
                    Draw(volume, view, w, h, quality, background, token);
                    return new(device!.Read(w, h), w, h);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Disable(ex); }
        }
        return VoxelRayRenderer.Shared.Render(volume, view, scale, quality, background, token);
    }
    public async Task<ImageSource?> PresentAsync(IVoxelVolume volume, FrameView view, VoxelQuality quality,
        IVoxelBackground? background, CancellationToken token)
    {
        dispatcher.VerifyAccess();
        if (!Enabled || Interlocked.Exchange(ref running, 1) != 0) return null;
        try
        {
            await Task.Run(() =>
            {
                lock (gate) Draw(volume, view, view.Width, view.Height, quality, background, token);
            }, token);
            token.ThrowIfCancellationRequested();
            if (!Enabled) return null;
            if (!dispatcher.CheckAccess()) return await dispatcher.InvokeAsync(() => Present(view), DispatcherPriority.Render, token);
            return Present(view);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Disable(ex);
            return null;
        }
        finally { Volatile.Write(ref running, 0); }
    }
    ImageSource? Present(FrameView view)
    {
        if (!Enabled) return null;
        image ??= new D3DImage();
        // The first back buffer has to be registered before WPF can report front-buffer availability.
        // Rebind every frame so display switches and adapter recovery require no persistent listener.
        image.Lock();
        try
        {
            IntPtr surface;
            lock (gate) surface = device!.Present();
            image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surface, true);
            image.AddDirtyRect(new Int32Rect(0, 0, view.Width, view.Height));
        }
        finally { image.Unlock(); }
        return image;
    }
    void Disable(Exception ex)
    {
        failed = true;
        LastFailure = ex.GetType().Name + " " + ex.HResult.ToString("X8") + " " + ex.Message;
        Release();
    }
    void Release()
    {
        lock (gate)
        {
            device?.Dispose();
            device = null; scene = null;
        }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (image is { } frame)
        {
            image = null;
            void Detach()
            {
                try
                {
                    frame.Lock();
                    try { frame.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero); }
                    finally { frame.Unlock(); }
                }
                catch (Exception e) when (e is InvalidOperationException or COMException) { }
            }
            if (dispatcher.CheckAccess()) Detach();
            else if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvoke(Detach);
        }
        if (Volatile.Read(ref running) != 0) _ = Task.Run(Release);
        else Release();
    }
}
