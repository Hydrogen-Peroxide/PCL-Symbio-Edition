// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Diagnostics;
using SchematicKit;
using PCLLF.WorldPreview.Wpf.Gpu;
using System.Numerics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCLLF.WorldPreview.Core;
using PCLLF.WorldPreview.Core.VoxelEngine;
using PCLLF.WorldPreview.Core.Worker;
using Point = System.Windows.Point;

namespace PCLLF.WorldPreview.Wpf;

public readonly record struct MapSelection(int X, int Y, int Z, string Name);
public sealed partial class HybridMapViewport : VoxelPreviewSurface
{
    readonly IWorldTileSource source;
    readonly bool forceCpu;
    readonly WorldChunkStream? chunks;
    readonly TilePyramidLayer layer;
    readonly HybridMapCamera camera = new();
    ChunkedVoxelVolume? DisplayVolume => Frame?.View.Volume as ChunkedVoxelVolume;
    readonly DispatcherTimer tick = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(28) };
    readonly DispatcherTimer probe = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
    readonly DispatcherTimer move = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    readonly DispatcherTimer cool = new(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(8) };
    readonly HashSet<Key> pressed = [];
    CancellationTokenSource? tiles;
    TileKey[] visible = [];
    TilePyramidLayer.Options paint = new();
    int[] structures = [5, 8, 9, 10, 13, 18, 19, 20, 24];
    IReadOnlyList<WorldFeaturePin> pins = [];
    IReadOnlyList<WorldPin> bookmarks = [];
    Point? drag;
    Point start, mouse;
    bool rotating, moved, disposed, requested, refreshTiles, needsRedraw, reading, probeRunning;
    bool hasSceneResources;
    int revision, readId, loaded, skipped;
    long lastFrame, lastProbe, lastMove;
    // Ground follows the column for markers. The camera keeps its initial reference
    // plane through panning, flying and background replacement of predicted chunks.
    float? ground, cameraGround;
    string? failure, notice;
    public WorldDimension Dimension { get; private set; }
    public int Slice { get; private set; }
    public WorldCameraMode Mode => camera.Mode;
    public bool Is3D => camera.Is3D;
    public Func<int, string>? StructureName { get; set; }
    public bool HasFailure => failure != null;
    public bool EmptyArea => loaded == 0 && !IsLoading && LoadedColumns == 0;
    public bool HasFrame => Frame != null;
    public bool Sharp => Frame?.Sharp == true && !requested && !IsRendering && !needsRedraw;
    public bool IsLoading => reading || chunks?.Loading == true || requested || refreshTiles;
    public int LoadedColumns => DisplayVolume?.Loaded ?? 0;
    public int ExactColumns => DisplayVolume?.Exact ?? 0;
    public ChunkKey? DisplayCenter => DisplayVolume?.Center;
    public int? DisplayedSlice => Frame?.View.Camera.Top;
    public long TileBytes => layer.Bytes;
    public long ChunkBytes => (chunks?.Bytes ?? 0) + (Save?.ColumnBytes ?? 0);
    public int StepsTo3D => camera.StepsTo3D;
    public double Scale => camera.BlocksPerPixel;
    public double Heading => Is3D ? camera.Yaw : 0;
    public int X => (int)Math.Floor(camera.X);
    public int Z => (int)Math.Floor(camera.Z);
    public int GroundY => (int)Math.Round(ground ?? Math.Min(Slice, 64));
    public MapSelection? Selection { get; private set; }
    public bool Animations { get; set; } = true;
    public bool GridLines { get; set; }
    public bool BiomeLabels { get; set; }
    public WorldHeight Limits => Save?.Height(Dimension) ?? WorldHeight.For(Dimension, Seed?.LegacyHeight == true);
    public SeedWorldSource? Seed => source as SeedWorldSource ?? (source as CompositeWorldTileSource)?.Seed;
    public SaveWorldSource? Save => source as SaveWorldSource ?? (source as CompositeWorldTileSource)?.Save;
    public event Action<string>? Status;
    public event Action<string>? Coordinates;
    public event Action? CameraChanged, SelectionChanged;
    public event Action<int>? SliceRequested;

    public HybridMapViewport(IWorldTileSource source, Func<WorldAssets>? assets = null,
        Func<CancellationToken, Task<IExactChunkSource?>>? worker = null, bool forceCpu = false, bool lowUsage = false)
    {
        this.source = source;
        this.forceCpu = forceCpu;
        Renderer = D3D11VoxelRenderer.Auto(forceCpu);
        MotionFloor = lowUsage ? .4 : .55;
        MinimumMovingWidth = lowUsage ? 360 : 540;
        if (lowUsage)
        {
            Animations = false;
            tick.Interval = TimeSpan.FromMilliseconds(60);
            probe.Interval = TimeSpan.FromMilliseconds(160);
        }
        layer = new(source);
        if (source is IVoxelChunkSource voxel) chunks = new(voxel, assets, worker, lowUsage);
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        tick.Tick += Tick;
        probe.Tick += Probe;
        move.Tick += MoveTick;
        cool.Tick += (_, _) => CoolDown();
        Presented += () =>
        {
            InvalidateVisual();
            PublishStatus();
            if (!disposed && !sleeping && !probeRunning) probe.Start();
        };
        Error += message => { failure = message; PublishStatus(); };
        IsVisibleChanged += (_, _) => SetSleeping(!IsVisible);
        Loaded += (_, _) => Schedule();
        Unloaded += (_, _) => Pause();
        SizeChanged += (_, _) => Schedule();
        LostMouseCapture += (_, _) => drag = null;
        LostKeyboardFocus += (_, _) => { pressed.Clear(); if (flight == null) move.Stop(); };
    }

    public void Navigate(WorldDimension dim, int x, int z, int slice, double? scale = null)
    {
        if (disposed) return;
        flight = null;
        if (Dimension != dim || X != x || Z != z) cameraGround = ground = null;
        bool reset = Dimension != dim;
        if (reset)
        {
            Reset();
            camera.ResetOrbit();
            SetSelection(null);
            visible = [];
            pins = [];
        }
        Dimension = dim; Slice = slice;
        camera.Move(x, z, scale ?? Scale);
        Schedule();
    }
    public void SetSlice(int y)
    {
        if (Slice == y) return;
        Slice = y;
        Schedule();
    }
    public void SelectMode(WorldCameraMode mode)
    {
        camera.Select(mode);
        if (mode != WorldCameraMode.Free) pressed.Clear();
        if (mode is WorldCameraMode.Free or WorldCameraMode.ThreeD && Scale > .65)
            FlyTo(X, Z, .35);
        else Schedule();
    }
    public void SetLighting(bool enabled) => SetLighting(enabled, enabled);
    public void SetLighting(bool shadows, bool smooth)
    {
        LightingEnabled = shadows;
        SmoothLightingEnabled = smooth;
        Schedule();
    }
    public void SetFilters(IEnumerable<int> types, bool slime, bool borders, int highlight)
    {
        var next = new TilePyramidLayer.Options(slime, borders, highlight);
        if (paint != next) { paint = next; layer.Clear(); }
        structures = types.Where(t => t > 0 && t < SeedWorldSource.Structures.Length).Distinct().ToArray();
        refreshTiles = true;
        Schedule();
    }
    public void SetPins(IReadOnlyList<WorldPin> points) { bookmarks = points; InvalidateVisual(); }
    public void Refresh(bool reloadChunks = true)
    {
        tiles?.Cancel();
        if (reloadChunks)
        {
            Save?.Refresh();
            chunks?.Reset();
            Reset();
            ground = null;
        }
        layer.Clear();
        refreshTiles = true;
        Schedule();
    }
    // Do not retain the last GPU window, material zip handles or a full flight cache indefinitely
    // while the player is browsing in 2D. Prewarmed columns are cheap to rebuild on the next zoom.
    void CoolDown()
    {
        cool.Stop();
        if (disposed || Is3D || !hasSceneResources) return;
        hasSceneResources = false;
        chunks?.CoolDown();
        Save?.TrimColumns();
        ReleaseSurface();
        Renderer = D3D11VoxelRenderer.Auto(forceCpu);
    }
    public void SetSelection(MapSelection? point)
    {
        Selection = point;
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }
    public void ResetOrbit() { cameraGround = null; camera.ResetOrbit(); Schedule(); }
    private bool sleeping;
    private void SetSleeping(bool value) {
        if (disposed || sleeping == value) return;
        sleeping = value;
        if (!value) { Schedule(); return; }
        // Keep the displayed image and camera. Stop new work, including in-flight
        // tile and voxel requests, without treating deactivation as closing the save.
        ++revision;
        tick.Stop(); move.Stop(); probe.Stop(); cool.Stop();
        pressed.Clear();
        drag = null;
        flight = null;
        tiles?.Cancel();
        chunks?.Stop();
        CancelPending();
        reading = false;
        refreshTiles = true;
    }

    void Schedule()
    {
        if (disposed) return;
        revision++;
        requested = true;
        if (!Is3D) {
            cameraGround = ground = null;
            if (Frame != null || IsRendering) Reset();
        }
        CameraChanged?.Invoke();
        if (!IsLoaded || sleeping) return;
        tick.Start();
        if (!paintQueued && Renderer is SchematicKit.IWpfVoxelRenderer { Enabled: true })
        {
            paintQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                paintQueued = false;
                if (requested && !disposed && !sleeping && IsLoaded) Tick(null, EventArgs.Empty);
            });
        }
        if (!Is3D) InvalidateVisual();
        probe.Start();
    }
    bool paintQueued;
    void Tick(object? sender, EventArgs e)
    {
        if (disposed || sleeping || !IsLoaded || ActualWidth < 1 || ActualHeight < 1) { tick.Stop(); return; }
        bool cameraMoved = requested;
        requested = false;
        var center = new ChunkKey(Dimension, X >> 4, Z >> 4);
        if (cameraMoved)
        {
            if (Is3D || Scale <= 1.5 && Mode != WorldCameraMode.Plan)
            {
                cool.Stop();
                hasSceneResources = true;
            }
            else if (hasSceneResources && !cool.IsEnabled) cool.Start();
            // Cover rotated viewport corners before falling back to the height field. The near
            // core keeps full columns and the outer ring keeps only sections that can be seen.
            double diagonal = Math.Sqrt(ActualWidth * ActualWidth + ActualHeight * ActualHeight) * Scale * .5;
            int radius = (int)Math.Ceiling((diagonal / Math.Max(.4, Math.Sin(camera.Pitch * Math.PI / 180)) + 40) / 16);
            chunks?.Target(center, Is3D, Scale <= 1.5 && Mode != WorldCameraMode.Plan, radius, Slice);
            var keys = layer.Visible(Dimension, Slice, camera.X, camera.Z, Scale, ActualWidth, ActualHeight, Is3D, camera.Pitch);
            if (refreshTiles || keys.Length != visible.Length || !keys.SequenceEqual(visible))
            {
                visible = keys;
                refreshTiles = false;
                LoadTiles(keys);
            }
        }
        bool changed = chunks?.Changed == true;
        if (changed) { needsRedraw = true; CameraChanged?.Invoke(); }
        if (Is3D && chunks != null && visible.Length > 0)
        {
            // A partial D3D scene re-uploads every visible column. Batch arrivals once the
            // first area is visible. Camera input and the completed window still draw immediately.
            bool batch = Renderer is D3D11VoxelRenderer { Presenting: true } && LoadedColumns > 80;
            bool ready = !IsLoading || (!batch || !IsRendering) &&
                Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds > (batch ? 320 : 115);
            if (cameraMoved || needsRedraw && ready)
            {
                lastFrame = Stopwatch.GetTimestamp();
                needsRedraw = false;
                RequestFrame(center);
            }
        }
        else if (needsRedraw || cameraMoved) { needsRedraw = false; InvalidateVisual(); }
        if (!requested && !IsLoading && !needsRedraw) tick.Stop();
        PublishStatus();
    }
    async void LoadTiles(TileKey[] keys)
    {
        tiles?.Cancel(); tiles?.Dispose();
        tiles = new();
        var ct = tiles.Token;
        int id = ++readId;
        var current = layer;
        var options = paint;
        var types = structures;
        int n = source.TilePixelSize << keys[0].ZoomLevel;
        int x0 = keys.Min(k => k.TileX) * n, x1 = (keys.Max(k => k.TileX) + 1) * n - 1;
        int z0 = keys.Min(k => k.TileZ) * n, z1 = (keys.Max(k => k.TileZ) + 1) * n - 1;
        var dim = Dimension;
        failure = null; reading = true;
        int fetched = 0, damaged = 0;
        try
        {
            PublishStatus();
            var filter = new FeatureFilter(Scale > 8 ? [] : types, 128);
            var markers = GetPins();
            async Task GetPins()
            {
                try
                {
                    var result = await source.QueryFeaturesAsync(dim, x0, z0, x1, z1, filter, ct);
                    if (!sleeping && id == readId && !ct.IsCancellationRequested) { pins = result; InvalidateVisual(); }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!sleeping && id == readId && !ct.IsCancellationRequested) failure = ex.GetBaseException().Message; }
            }
            var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 };
            await Parallel.ForEachAsync(keys, parallel, async (key, token) =>
            {
                var tile = await current.LoadAsync(key, options, token).ConfigureAwait(false);
                if (tile.Data != null)
                {
                    if (tile.Data.SkippedChunks == 0 || tile.Data.LoadedChunks > 0) Interlocked.Increment(ref fetched);
                    Interlocked.Add(ref damaged, tile.Data.SkippedChunks);
                    Volatile.Write(ref needsRedraw, true);
                }
            });
            await markers;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) failure = ex.GetBaseException().Message; }
        finally
        {
            if (!sleeping && id == readId && !ct.IsCancellationRequested)
            {
                loaded = fetched; skipped = damaged;
                reading = false;
                needsRedraw = true;
                tick.Start(); probe.Start();
                PublishStatus();
            }
        }
    }
    void RequestFrame(ChunkKey center)
    {
        var volume = chunks!.Snapshot(center, Limits, Slice);
        var slot = volume.Column(X - volume.OriginX, Z - volume.OriginZ);
        if (slot != null)
        {
            int y = slot.ColumnMaxY[(Z & 15) * 16 + (X & 15)];
            if (y != short.MinValue) ground = y + 1;
        }
        if (volume.Loaded == 0 && reading && Frame == null) return;
        cameraGround ??= ground;
        float floor = Math.Min(Slice + 1, cameraGround ?? 64);
        var view = camera.Frame(volume.OriginX, volume.OriginZ, floor, Slice, ActualWidth, ActualHeight,
            Math.Min(VisualTreeHelper.GetDpi(this).DpiScaleX, Math.Min(1600 / ActualWidth, 1100 / ActualHeight)));
        var horizon = new MapHorizon(layer, visible, volume, floor, Slice);
        Submit(new(volume, view, horizon, VoxelQuality.Full));
    }
    void PublishStatus()
    {
        if (disposed) return;
        string message = failure ?? (Is3D ? chunks?.Detail : null) ??
            (reading && loaded == 0 ? Save == null ? "正在预测群系…" : "正在读取区块…" :
            skipped > 0 ? $"已跳过 {skipped} 个暂不可读区块 · 刷新可重试" :
            loaded == 0 && !IsLoading && LoadedColumns == 0 ? "此处没有已生成的区块" :
            Is3D ? Save != null ? $"存档 3D · {ExactColumns} 个真实区块" :
                ExactColumns == 0 ? "估算地形" : $"真实地形 · {ExactColumns} 个区块" :
            Scale > 8 && structures.Length > 0 && Seed != null ? "放大查看结构" :
            Save == null ? "群系预测" : source is CompositeWorldTileSource { Overlay: true } ? "存档 + 未探索区域预测" : "存档实景");
        if (message == notice) return;
        notice = message;
        Status?.Invoke(message);
    }
    void Pause()
    {
        tick.Stop(); move.Stop(); probe.Stop(); cool.Stop();
        flight = null; pressed.Clear();
        tiles?.Cancel();
        chunks?.Stop();
        Reset();
        reading = false;
        refreshTiles = true;
    }
    public override void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Pause();
        tiles?.Dispose(); tiles = null;
        base.Dispose(); chunks?.Dispose();
        layer.Clear(); source.Dispose();
        pins = []; bookmarks = []; visible = []; structures = [];
        targets.Clear();
        Status = Coordinates = null;
        CameraChanged = SelectionChanged = null;
        SliceRequested = null;
    }
}
