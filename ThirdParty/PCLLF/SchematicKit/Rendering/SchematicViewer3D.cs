using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace SchematicKit;

/// <summary>
///     可拖动旋转、平移、滚轮缩放的原理图 3D 预览。
///     默认使用和世界预览共用的体素渲染器，按需保留 WPF 网格路径。
///     楼梯、台阶、栅栏、门等非完整方块优先按客户端 JAR 里的模型还原，缺模型时用内置近似形状。
/// </summary>
public sealed partial class SchematicViewer3D : UserControl, IDisposable
{
    // 每个面需要四个顶点、四个 UV 和六个索引，预算同时限制内存和 WPF 提交的几何量。
    private const int MaxMeshQuads = 65_536;

    private const double MinZoom = 0.002d;
    private const double InitialPitch = 18d;
    private const double InitialYaw = -35d;

    private readonly PerspectiveCamera _camera = new() { FieldOfView = 35d };
    private readonly DispatcherTimer _moveTimer;
    private readonly AxisAngleRotation3D _pitch = new(new Vector3D(1d, 0d, 0d), InitialPitch);
    private readonly HashSet<Key> _pressedKeys = [];
    private readonly DispatcherTimer _spinTimer;
    private TextureAtlas _textures;
    private bool _disposed;
    private readonly Viewport3D _viewport = new();
    private readonly Dictionary<long, int> _voxels = [];
    private readonly List<Voxel?> _palette = [null];
    private RenderBounds _bounds;
    private DenseVoxels? _dense;
    private VoxelScene? _voxelScene;
    private bool _useVoxelView;
    private MeshGeometry3D? _fullMesh;
    private Transform3DGroup? _sceneTransform;
    private SchematicData? _source;
    private readonly AxisAngleRotation3D _yaw = new(new Vector3D(0d, 1d, 0d), InitialYaw);

    private GeometryModel3D? _geometryModel;
    private double _halfHorizontal = 1d;
    private MouseButton? _dragButton;
    private Point _lastPoint;
    private Vector3D _pan;
    private TranslateTransform3D? _panTransform;
    private double _radius = 1d;
    private CancellationTokenSource? _layerWork;
    private int? _visibleLayer;
    private double _zoom = 1d;

    // 出场动画：模型从下方升起、放大并淡入，顺带多转半圈后停在初始视角。只改变换，不重建网格。
    private const double IntroSeconds = 0.9d;
    private readonly bool _animate;
    private readonly ScaleTransform3D _introScale = new(1d, 1d, 1d);
    private readonly AxisAngleRotation3D _introSpin = new(new Vector3D(0d, 1d, 0d), 0d);
    private readonly TranslateTransform3D _introLift = new();
    private System.Diagnostics.Stopwatch? _introClock;
    private bool _introRunning;

    public SchematicViewer3D(TextureAtlas textures, bool animate)
    {
        _textures = textures;
        _voxelImage.Error+=message=>SchematicOptions.Log(new InvalidOperationException(message),"绘制投影视野失败");
        _animate = animate;
        _viewport.Camera = _camera;
        _viewport.ClipToBounds = true;
        _viewport.IsHitTestVisible = false; // 鼠标由外层接收，拖动时无需拾取模型三角形。
        Content = new Grid { Background = Brushes.Transparent, Children = { _viewport } };
        Cursor = Cursors.Hand;

        // 自动缓慢旋转，用户开始拖动后停止，避免与手动操作抢夺视角
        _spinTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16d) };
        _spinTimer.Tick += (_, _) => {
            _yaw.Angle -= 0.12d;
            if (_useVoxelView && !_introRunning) RequestVoxelFrame();
        };
        // WASD 平移：按住时按帧移动，松开即停
        _moveTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16d) };
        _moveTimer.Tick += (_, _) => ApplyMove();
        Focusable = true;
        KeyDown += OnViewerKeyDown;
        KeyUp += OnViewerKeyUp;
        LostKeyboardFocus += (_, _) =>
        {
            _pressedKeys.Clear();
            _moveTimer.Stop();
        };

        Loaded += (_, _) =>
        {
            if (_disposed) return;
            if (!_suspended && animate && !IsLargePreview && PreferMesh) _spinTimer.Start();
            if (Window.GetWindow(this)?.IsActive == true) Focus();
            RequestVoxelFrame();
        };
        Unloaded += (_, _) =>
        {
            _spinTimer.Stop();
            _moveTimer.Stop();
            FinishIntro();
            _voxelImage.CancelPending();
            _requestedView = null;
            _voxelImage.ReleaseSurface();
            _layerWork?.Cancel();
            _pressedKeys.Clear();
            EndDrag();
        };

        SizeChanged += (_, _) => UpdateCamera();
        UpdateCamera();
    }

    /// <summary>原理图最低层（Y 坐标）。</summary>
    public int MinLayer { get; private set; }

    /// <summary>原理图最高层（Y 坐标）。</summary>
    public int MaxLayer { get; private set; }

    public bool IsLargePreview { get; private set; }

    public void ResetView()
    {
        BeginInteraction();
        _voxelImage.CancelPending();
        _yaw.Angle = InitialYaw;
        _pitch.Angle = InitialPitch;
        _zoom = 1d;
        SetPan(default);
    }

    /// <summary>当前显示的最高层（Y 坐标）上限；为 null 时显示全部方块。</summary>
    public int? VisibleTopLayer
    {
        get => _visibleLayer;
        set
        {
            if (_visibleLayer == value) return;
            _visibleLayer = value;
            ScheduleRebuild();
        }
    }

    public static bool CanRender(SchematicData? data) => data is { IsEmpty: false };

    public async Task InitializeAsync(SchematicData data, CancellationToken cancellationToken = default)
    {
        if (!CanRender(data)) return;
        bool large = data.Blocks.Count > SchematicService.LargeProjectionBlockThreshold;
        var mesh = await Task.Run<MeshGeometry3D?>(() => {
            data.TryGetBounds(out var minX, out var minY, out var minZ, out var maxX, out var maxY, out var maxZ);
            _bounds = new RenderBounds(minX, minY, minZ, maxX, maxY, maxZ);
            _source = data;
            if (PreferMesh && (!large || _bounds.SupportsDenseIndex(data.Blocks.Count))) {
                IndexDetailedBlocks(data.Blocks, large, cancellationToken);
                var detailed = BuildDetailedMesh(null, cancellationToken);
                if (detailed is not null) {
                    if (large) _source = null;
                    return detailed;
                }

                _dense = null;
                _voxels.Clear();
                _voxels.TrimExcess();
                _palette.RemoveRange(1, _palette.Count - 1);
                _palette.TrimExcess();
            }

            _voxelScene = BuildVoxelScene(data.Blocks, cancellationToken);
            _source = null;
            return null;
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        MinLayer = _bounds.MinY;
        MaxLayer = _bounds.MaxY;
        _useVoxelView = mesh is null;
        IsLargePreview = large || PreferMesh && _useVoxelView;
        _fullMesh = mesh;
        if (IsLargePreview) _spinTimer.Stop();

        var width = (double)_bounds.Width;
        var height = (double)_bounds.Height;
        var length = (double)_bounds.Length;
        var centerX = _bounds.MinX + width / 2d;
        var centerY = _bounds.MinY + height / 2d;
        var centerZ = _bounds.MinZ + length / 2d;
        _radius = Math.Max(1d, 0.5d * Math.Sqrt(width * width + height * height + length * length));
        _halfHorizontal = Math.Max(0.5d, 0.5d * Math.Sqrt(width * width + length * length));

        var root = new Model3DGroup();
        // 纯环境光会让所有面颜色相同、看不出立体感，因此加一盏主光和一盏补光
        root.Children.Add(new AmbientLight(Color.FromRgb(115, 115, 115)));
        root.Children.Add(new DirectionalLight(Color.FromRgb(130, 130, 130), new Vector3D(-0.4d, -0.9d, -0.6d)));
        root.Children.Add(new DirectionalLight(Color.FromRgb(48, 48, 48), new Vector3D(0.5d, -0.2d, 0.8d)));

        // 先转朝向，再沿屏幕横轴俯仰，避免纵向拖动把模型翻向两侧。
        var transform = new Transform3DGroup();
        transform.Children.Add(new TranslateTransform3D(-centerX, -centerY, -centerZ));
        transform.Children.Add(_introScale);
        transform.Children.Add(new RotateTransform3D(_introSpin));
        // Move the point we are looking at to the origin before orbiting around it.
        _panTransform = new TranslateTransform3D(_pan.X, _pan.Y, _pan.Z);
        transform.Children.Add(_panTransform);
        transform.Children.Add(new RotateTransform3D(_yaw));
        transform.Children.Add(new RotateTransform3D(_pitch));
        transform.Children.Add(_introLift);
        _sceneTransform = transform;

        var scene = new Model3DGroup { Transform = transform };
        if (mesh is { Positions.Count: > 0 })
        {
            var brush = new ImageBrush(_textures.Image)
            {
                Stretch = Stretch.Fill,
                TileMode = TileMode.None,
                // 必须用绝对坐标映射：默认的 RelativeToBoundingBox 会按当前网格的 UV 包围盒拉伸整张贴图集，
                // 分层剖切后只用到了部分方块状态、UV 包围盒跟着变化，贴图就会整体错位变形
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0d, 0d, 1d, 1d)
            };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
            brush.Freeze();
            var material = new DiffuseMaterial(brush);
            material.Freeze();
            _geometryModel = new GeometryModel3D
            {
                Geometry = mesh,
                Material = material,
                // 同时设置背面材质，避免个别面绕序相反时被剔除而露出空洞
                BackMaterial = material
            };
            scene.Children.Add(_geometryModel);
        }

        root.Children.Add(scene);
        _viewport.Children.Add(new ModelVisual3D { Content = root });
        if (_useVoxelView) ShowVoxelView();
        UpdateCamera();
        StartIntro();
    }

    private bool _suspended, _resumeSpin;

    /// <summary>Stop transient rendering, keeping the last visible frame and user camera.</summary>
    public void SetSuspended(bool suspended) {
        if (_disposed || _suspended == suspended) return;
        _suspended = suspended;
        if (suspended) {
            _resumeSpin = _spinTimer.IsEnabled;
            _spinTimer.Stop();
            _moveTimer.Stop();
            _pressedKeys.Clear();
            EndDrag();
            FinishIntro();
            _voxelImage.CancelPending();
            _requestedView = null;
        } else if (IsLoaded) {
            if (_resumeSpin && !IsLargePreview && PreferMesh) _spinTimer.Start();
            RequestVoxelFrame();
        }
    }

    private void StartIntro()
    {
        if (_suspended || !_animate || IsLargePreview || (_geometryModel is null && !_useVoxelView)) return;
        _introRunning = true;
        _introClock = null; // starts on the first frame the viewer is actually on screen
        ApplyIntro(0d);
        CompositionTarget.Rendering += OnIntroFrame;
    }

    private void OnIntroFrame(object? sender, EventArgs e)
    {
        if (!_introRunning) return;
        if (!IsLoaded || !IsVisible) return;
        _introClock ??= System.Diagnostics.Stopwatch.StartNew();
        double progress = _introClock.Elapsed.TotalSeconds / IntroSeconds;
        if (progress >= 1d) { FinishIntro(); return; }
        ApplyIntro(progress);
    }

    private void ApplyIntro(double progress)
    {
        double settle = 1d - Math.Pow(1d - progress, 3d); // ease-out cubic
        // ease-out back: a slight overshoot before resting at full size
        const double overshoot = 1.4d;
        double back = 1d + (overshoot + 1d) * Math.Pow(progress - 1d, 3d) + overshoot * Math.Pow(progress - 1d, 2d);
        double scale = 0.78d + 0.22d * back;
        _introScale.ScaleX = _introScale.ScaleY = _introScale.ScaleZ = scale;
        _introSpin.Angle = 50d * (1d - settle);
        _introLift.OffsetY = -_radius * 0.35d * (1d - settle);
        _viewport.Opacity = Math.Clamp(progress * 2.6d, 0d, 1d);
        if (_useVoxelView) {
            _voxelImage.Opacity = _viewport.Opacity;
            RequestVoxelFrame();
        }
    }

    /// <summary>直接跳到出场动画的最终状态（用户开始操作、控件卸载或动画播完时）。</summary>
    private void FinishIntro()
    {
        if (!_introRunning) return;
        _introRunning = false;
        CompositionTarget.Rendering -= OnIntroFrame;
        _introClock = null;
        _introScale.ScaleX = _introScale.ScaleY = _introScale.ScaleZ = 1d;
        _introSpin.Angle = 0d;
        _introLift.OffsetY = 0d;
        _viewport.ClearValue(OpacityProperty);
        _voxelImage.ClearValue(OpacityProperty);
        if (_useVoxelView) RequestVoxelFrame();
    }

    // An unloaded viewer may be reattached during a transition. Only the
    // preview owner can permanently retire the scene and its texture atlas.
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (IsKeyboardFocusWithin) Keyboard.ClearFocus();
        var focusScope = FocusManager.GetFocusScope(this);
        if (ReferenceEquals(FocusManager.GetFocusedElement(focusScope), this))
            FocusManager.SetFocusedElement(focusScope, null);
        _moveTimer.Stop();
        _spinTimer.Stop();
        _useVoxelView = false;
        FinishIntro();
        _layerWork?.Cancel();
        EndDrag();
        _voxelImage.Dispose();
        _viewport.Children.Clear();
        _geometryModel = null;
        _fullMesh = null;
        _voxelScene = null;
        _requestedView = null;
        if (_layerWork is null) ReleaseIndex();
    }

    private void ReleaseIndex()
    {
        _source = null;
        _dense = null;
        _voxels.Clear();
        _voxels.TrimExcess();
        _palette.Clear();
        _palette.TrimExcess();
        _textures = null!;
    }

    private async void ScheduleRebuild(bool cameraOnly = false)
    {
        if (_fullMesh is null && _voxelScene is null) return;
        if (cameraOnly) { RequestVoxelFrame(); return; }
        _voxelImage.CancelPending();
        _layerWork?.Cancel();
        int? top = _visibleLayer is { } layer && layer < MaxLayer ? layer : null;
        if (top is null && _fullMesh is not null) {
            _useVoxelView = false;
            _voxelImage.CancelPending();
            _requestedView = null;
            _voxelImage.Visibility = Visibility.Collapsed;
            _viewport.Visibility = Visibility.Visible;
            if (_geometryModel is not null) _geometryModel.Geometry = _fullMesh;
            return;
        }
        if (_voxelScene is not null) {
            ShowVoxelView();
            RequestVoxelFrame();
            return;
        }
        if (_geometryModel is null) return;
        using var work = new CancellationTokenSource();
        _layerWork = work;
        try {
            await Task.Delay(65, work.Token);
            var mesh = await Task.Run(() => BuildDetailedMesh(top, work.Token), work.Token);
            work.Token.ThrowIfCancellationRequested();
            if (mesh is not null) { _geometryModel.Geometry = mesh; return; }
            var scene = await Task.Run(() => BuildVoxelScene(_source?.Blocks ?? EnumerateDenseBlocks(work.Token), work.Token), work.Token);
            work.Token.ThrowIfCancellationRequested();
            _voxelScene = scene;
            ShowVoxelView();
            RequestVoxelFrame();
        } catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception error) { SchematicOptions.Log(error, "构建投影分层预览失败"); }
        finally {
            if (ReferenceEquals(_layerWork, work)) {
                _layerWork = null;
                if (_disposed) ReleaseIndex();
            }
        }
    }

    private void IndexDetailedBlocks(List<SchematicBlock> blocks, bool denseIndex, CancellationToken cancellationToken)
    {
        if (denseIndex) _dense = new DenseVoxels(_bounds);
        else _voxels.EnsureCapacity(blocks.Count);
        var states = new Dictionary<(string Name, string? Properties), int>();
        var faceCache = new Dictionary<string, BlockFaces>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = (block.Name, block.Properties);
            if (!states.TryGetValue(state, out int id)) {
                if (!_textures.IsMissing(block.Name)) {
                    id = _palette.Count;
                    _palette.Add(CreateVoxel(block.Name, block.Properties, faceCache));
                }
                states.Add(state, id);
            }
            if (id == 0) continue;
            if (_dense is { } dense) dense.Set(block.X, block.Y, block.Z, id);
            else _voxels[VoxelKey(block.X, block.Y, block.Z)] = id;
        }
    }

    private Voxel CreateVoxel(string blockName, string? properties, Dictionary<string, BlockFaces> faceCache)
    {
        var id = TrimId(blockName);
        var model = _textures.Models.Get(blockName, properties);
        var full = model?.IsFullCube ?? IsFullBlock(id, properties);
        var faces = model is { UseFastPath: true } cube ? GetCubeFaces(cube) : GetFaces(blockName, faceCache);
        bool opaque = full && IsOpaque(id) && !_textures.HasTransparentTexture(blockName, model);
        return new Voxel(blockName, id, properties, opaque, model, faces);
    }

    private MeshGeometry3D? BuildDetailedMesh(int? topLayer, CancellationToken cancellationToken)
    {
        var mesh = new MeshBuilder(_dense is null ? 0 : MaxMeshQuads);
        if (_dense is { } dense) {
            int top = Math.Min(topLayer ?? _bounds.MaxY, _bounds.MaxY);
            for (int y = _bounds.MinY; y <= top; y++) {
                cancellationToken.ThrowIfCancellationRequested();
                for (int z = _bounds.MinZ; z <= _bounds.MaxZ; z++) {
                    cancellationToken.ThrowIfCancellationRequested();
                    int offset = dense.GetRowOffset(y, z);
                    for (int x = _bounds.MinX; x <= _bounds.MaxX; x++, offset++) {
                        int id = dense.Cells[offset];
                        if (id == 0) continue;
                        AddDetailedBlock(mesh, _palette[id]!, x, y, z, topLayer);
                        if (mesh.OverBudget) return null;
                    }
                }
            }
        } else {
            foreach (var pair in _voxels) {
                cancellationToken.ThrowIfCancellationRequested();
                var (x, y, z) = UnpackVoxelKey(pair.Key);
                if (topLayer is { } top && y > top) continue;
                AddDetailedBlock(mesh, _palette[pair.Value]!, x, y, z, topLayer);
                if (mesh.OverBudget) return null;
            }
        }
        return mesh.ToMeshGeometry3D();
    }

    private void AddDetailedBlock(MeshBuilder mesh, Voxel voxel, int x, int y, int z, int? topLayer)
    {
        if (voxel.Model is { UseFastPath: true }) AddFullBlock(mesh, x, y, z, voxel.Faces, topLayer);
        else if (voxel.Model is { } model) AddModelQuads(mesh, model, x, y, z, topLayer);
        else if (!TryAddShaped(mesh, voxel.Id, voxel.Properties, x, y, z, voxel.Faces, this))
            AddFullBlock(mesh, x, y, z, voxel.Faces, topLayer);
    }

    private BlockFaces GetCubeFaces(BlockModel cube) => new(
        _textures.GetTexture(cube.TopTexture).Uv, _textures.GetTexture(cube.BottomTexture).Uv,
        _textures.GetTexture(cube.SideTexture).Uv);

    /// <summary>按模型面列表添加几何；带 cullface 的面在邻居是实心整格时剔除。</summary>
    private void AddModelQuads(MeshBuilder mesh, BlockModel model, int x, int y, int z, int? topLayer)
    {
        foreach (var quad in model.Quads)
        {
            if (mesh.OverBudget) break;
            if (quad.Cull is { } cull && IsOccluded(mesh, x, y, z, cull, topLayer)) continue;
            var texture = _textures.GetTexture(quad.Texture);
            mesh.AddQuad(
                new Point3D(x + quad.P0.X, y + quad.P0.Y, z + quad.P0.Z),
                new Point3D(x + quad.P1.X, y + quad.P1.Y, z + quad.P1.Z),
                new Point3D(x + quad.P2.X, y + quad.P2.Y, z + quad.P2.Z),
                new Point3D(x + quad.P3.X, y + quad.P3.Y, z + quad.P3.Z),
                quad.Uv[0], quad.Uv[1], quad.Uv[2], quad.Uv[3], texture);
        }
    }

    /// <summary>判断某个方向的邻居是否会把该面完全挡住。</summary>
    private bool IsOccluded(MeshBuilder mesh, int x, int y, int z, string cullFace, int? topLayer)
    {
        var (dx, dy, dz) = cullFace switch
        {
            "north" => (0, 0, -1),
            "south" => (0, 0, 1),
            "west" => (-1, 0, 0),
            "east" => (1, 0, 0),
            "up" => (0, 1, 0),
            _ => (0, -1, 0)
        };
        return IsVisibleOpaqueBlockAt(mesh, x + dx, y + dy, z + dz, topLayer);
    }

    private void AddFullBlock(MeshBuilder mesh, int x, int y, int z, BlockFaces faces, int? topLayer)
    {
        var x0 = x;
        var x1 = x + 1d;
        var y0 = y;
        var y1 = y + 1d;
        var z0 = z;
        var z1 = z + 1d;

        // 只在邻居是完整方块时才剔除该面；台阶、楼梯等非完整方块挡不住整面
        // 分层剖开时，被剖掉的邻居不算遮挡，否则顶面会露出空洞
        if (!IsVisibleOpaqueBlockAt(mesh, x, y, z + 1, topLayer))
            mesh.AddQuad(new Point3D(x0, y1, z1), new Point3D(x1, y1, z1),
                new Point3D(x1, y0, z1), new Point3D(x0, y0, z1), faces.Side);
        if (!IsVisibleOpaqueBlockAt(mesh, x, y, z - 1, topLayer))
            mesh.AddQuad(new Point3D(x1, y1, z0), new Point3D(x0, y1, z0),
                new Point3D(x0, y0, z0), new Point3D(x1, y0, z0), faces.Side);
        if (!IsVisibleOpaqueBlockAt(mesh, x + 1, y, z, topLayer))
            mesh.AddQuad(new Point3D(x1, y1, z1), new Point3D(x1, y1, z0),
                new Point3D(x1, y0, z0), new Point3D(x1, y0, z1), faces.Side);
        if (!IsVisibleOpaqueBlockAt(mesh, x - 1, y, z, topLayer))
            mesh.AddQuad(new Point3D(x0, y1, z0), new Point3D(x0, y1, z1),
                new Point3D(x0, y0, z1), new Point3D(x0, y0, z0), faces.Side);
        if (!IsVisibleOpaqueBlockAt(mesh, x, y + 1, z, topLayer))
            mesh.AddQuad(new Point3D(x0, y1, z0), new Point3D(x1, y1, z0),
                new Point3D(x1, y1, z1), new Point3D(x0, y1, z1), faces.Top);
        if (!IsVisibleOpaqueBlockAt(mesh, x, y - 1, z, topLayer))
            mesh.AddQuad(new Point3D(x0, y0, z1), new Point3D(x1, y0, z1),
                new Point3D(x1, y0, z0), new Point3D(x0, y0, z0), faces.Bottom);
    }

    /// <summary>按方块名与状态生成非完整方块的形状；返回 false 时按完整方块处理。</summary>
    private static bool TryAddShaped(MeshBuilder mesh, string id, string? props, int x, int y, int z, BlockFaces f, SchematicViewer3D? owner)
    {
        var x0 = x;
        var x1 = x + 1d;
        var y0 = y;
        var y1 = y + 1d;
        var z0 = z;
        var z1 = z + 1d;
        // 旧版本告示牌只提供粒子贴图。壁挂牌靠近支撑面，吊牌不绘制落地立柱。
        if (id.EndsWith("_sign", StringComparison.Ordinal))
        {
            bool wall = id.Contains("_wall_", StringComparison.Ordinal);
            bool hanging = id.EndsWith("_hanging_sign", StringComparison.Ordinal);
            var (fx, fz) = FacingVector(Prop(props, "facing"));
            if (wall && !hanging)
            {
                AddMountedPanel(mesh, x, y + .25, z, .5, fx, fz, 1d / 12, f);
                return true;
            }

            int start = mesh.PositionCount;
            if (hanging)
            {
                AddBox(mesh, x + .0625, y, z + .4375, x + .9375, y + .625, z + .5625, f);
                if (wall) AddBox(mesh, x, y + .875, z + .375, x1, y1, z + .625, f);
                for (int i = 0; i < 2; i++)
                {
                    double left = x + .15625 + i * .625;
                    AddBox(mesh, left, y + .625, z + .46875, left + .0625, y1, z + .53125, f);
                }
            }
            else
            {
                AddBox(mesh, x + .46, y, z + .46, x + .54, y + .5, z + .54, f);
                AddBox(mesh, x, y + .5, z + .46, x1, y1, z + .54, f);
            }
            int rotation = wall ? (fx == 0 ? 0 : 4) : ParseInt(Prop(props, "rotation"), 0) & 15;
            if (rotation != 0) mesh.RotateY(start, x + .5, z + .5, -rotation * 22.5);
            return true;
        }

        if (id.EndsWith("_bed", StringComparison.Ordinal))
        {
            AddBox(mesh, x0, y0, z0, x1, y0 + 0.5625d, z1, f);
            return true;
        }

        if (id.EndsWith("_banner", StringComparison.Ordinal))
        {
            if (id.EndsWith("_wall_banner", StringComparison.Ordinal))
            {
                var (fx, fz) = FacingVector(Prop(props, "facing"));
                AddMountedPanel(mesh, x, y, z, 1, fx, fz, .0625, f);
            }
            else
            {
                int start = mesh.PositionCount;
                AddBox(mesh, x + .46, y, z + .46, x + .54, y1, z + .54, f);
                AddBox(mesh, x + .1875, y + .1875, z + .54, x + .8125, y1, z + .575, f);
                mesh.RotateY(start, x + .5, z + .5, -(ParseInt(Prop(props, "rotation"), 0) & 15) * 22.5);
            }
            return true;
        }

        if (IsSkull(id))
        {
            bool wall = id.Contains("_wall_", StringComparison.Ordinal);
            var (fx, fz) = FacingVector(Prop(props, "facing"));
            double left = x + .25 - (wall ? fx * .25 : 0), back = z + .25 - (wall ? fz * .25 : 0);
            double bottom = wall ? y + .25 : y;
            int start = mesh.PositionCount;
            AddBox(mesh, left, bottom, back, left + .5, bottom + .5, back + .5, f);
            if (!wall) mesh.RotateY(start, x + .5, z + .5, -(ParseInt(Prop(props, "rotation"), 0) & 15) * 22.5);
            return true;
        }

        if (id is "chest" or "trapped_chest" or "ender_chest" || id.EndsWith("copper_chest", StringComparison.Ordinal))
        {
            int side = Prop(props, "type") switch { "left" => 1, "right" => -1, _ => 0 };
            var (fx, fz) = FacingVector(Prop(props, "facing"));
            int dx = -fz * side, dz = fx * side;
            AddBox(mesh, x + (dx < 0 ? 0 : .0625), y, z + (dz < 0 ? 0 : .0625),
                x1 - (dx > 0 ? 0 : .0625), y + .875, z1 - (dz > 0 ? 0 : .0625), f);
            return true;
        }

        if (id == "decorated_pot")
        {
            AddBox(mesh, x + .0625, y, z + .0625, x + .9375, y + .8125, z + .9375, f);
            AddBox(mesh, x + .3125, y + .8125, z + .3125, x + .6875, y1, z + .6875, f);
            return true;
        }

        if (id is "chain" or "iron_chain" or "copper_chain" or "exposed_copper_chain" or "weathered_copper_chain"
            or "oxidized_copper_chain")
        {
            var axis = Prop(props, "axis");
            double ix = axis == "x" ? 0 : .4375, iy = axis is "x" or "z" ? .4375 : 0, iz = axis == "z" ? 0 : .4375;
            AddBox(mesh, x + ix, y + iy, z + iz, x1 - ix, y1 - iy, z1 - iz, f);
            return true;
        }

        if (id == "snow")
        {
            var layers = Math.Clamp(ParseInt(Prop(props, "layers"), 1), 1, 8);
            AddBox(mesh, x0, y0, z0, x1, y0 + layers * 0.125d, z1, f);
            return true;
        }

        if (id.EndsWith("_slab", StringComparison.Ordinal))
        {
            var type = Prop(props, "type") ?? Prop(props, "half");
            // 双台阶就是完整方块，交给完整方块分支
            if (string.Equals(type, "double", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(type, "top", StringComparison.OrdinalIgnoreCase))
                AddBox(mesh, x0, y0 + 0.5d, z0, x1, y1, z1, f);
            else
                AddBox(mesh, x0, y0, z0, x1, y0 + 0.5d, z1, f);
            return true;
        }

        if (id.EndsWith("_stairs", StringComparison.Ordinal))
        {
            bool top = Prop(props, "half") == "top";
            var (fx, fz) = FacingVector(Prop(props, "facing"));
            string? shape = Prop(props, "shape");
            // 倒置只翻转高度。转角楼梯的凸起分别占一格的 1/4、1/2 或 3/4。
            double baseY = y + (top ? .5 : 0), stepY = y + (top ? 0 : .5);
            AddBox(mesh, x, baseY, z, x1, baseY + .5, z1, f);
            int side = shape is "inner_left" or "outer_left" ? 1 : -1;
            int sx = fz * side, sz = -fx * side;
            void Step(int dx, int dz) => AddBox(mesh,
                x + (dx > 0 ? .5 : 0), stepY, z + (dz > 0 ? .5 : 0),
                x1 - (dx < 0 ? .5 : 0), stepY + .5, z1 - (dz < 0 ? .5 : 0), f);
            if (shape is "outer_left" or "outer_right") Step(fx + sx, fz + sz);
            else
            {
                Step(fx, fz);
                if (shape is "inner_left" or "inner_right") Step(sx - fx, sz - fz);
            }
            return true;
        }

        if (id.EndsWith("_fence_gate", StringComparison.Ordinal))
        {
            var (_, fz) = FacingVector(Prop(props, "facing"));
            var open = string.Equals(Prop(props, "open"), "true", StringComparison.OrdinalIgnoreCase);
            var alongX = fz != 0;
            const double t0 = 0.4375d;
            const double t1 = 0.5625d;
            if (alongX)
            {
                AddBox(mesh, x0, y0, z0 + t0, x0 + 0.125d, y1, z0 + t1, f);
                AddBox(mesh, x1 - 0.125d, y0, z0 + t0, x1, y1, z0 + t1, f);
                if (!open) AddBox(mesh, x0 + 0.125d, y0, z0 + t0, x1 - 0.125d, y1, z0 + t1, f);
            }
            else
            {
                AddBox(mesh, x0 + t0, y0, z0, x0 + t1, y1, z0 + 0.125d, f);
                AddBox(mesh, x0 + t0, y0, z1 - 0.125d, x0 + t1, y1, z1, f);
                if (!open) AddBox(mesh, x0 + t0, y0, z0 + 0.125d, x0 + t1, y1, z1 - 0.125d, f);
            }

            return true;
        }

        bool fence = id.EndsWith("_fence", StringComparison.Ordinal);
        bool wallBlock = id.EndsWith("_wall", StringComparison.Ordinal);
        if (fence || wallBlock || id.EndsWith("_pane", StringComparison.Ordinal) || id == "iron_bars")
        {
            double post = fence ? .125 : wallBlock ? .25 : .0625;
            bool hasPost = !wallBlock || Prop(props, "up") != "false";
            if (hasPost) AddBox(mesh, x + .5 - post, y, z + .5 - post, x + .5 + post, y1, z + .5 + post, f);
            Connect("east", 1, 0);
            Connect("west", -1, 0);
            Connect("south", 0, 1);
            Connect("north", 0, -1);
            return true;

            void Connect(string direction, int dx, int dz)
            {
                string? state = Prop(props, direction);
                if (state is "none" or "false" || state is null && owner?.FindVoxel(mesh, x + dx, y, z + dz) is null) return;
                double half = wallBlock ? .1875 : .0625;
                double inset = hasPost ? post : 0;
                double left = dx < 0 ? x : x + .5 + (dx > 0 ? inset : -half);
                double right = dx > 0 ? x1 : x + .5 - (dx < 0 ? inset : -half);
                double back = dz < 0 ? z : z + .5 + (dz > 0 ? inset : -half);
                double front = dz > 0 ? z1 : z + .5 - (dz < 0 ? inset : -half);
                if (fence)
                {
                    AddBox(mesh, left, y + .375, back, right, y + .5625, front, f);
                    AddBox(mesh, left, y + .75, back, right, y + .9375, front, f);
                }
                else AddBox(mesh, left, y, back, right, wallBlock && state != "tall" ? y + .875 : y1, front, f);
            }
        }

        if (id.EndsWith("_trapdoor", StringComparison.Ordinal))
        {
            const double t = 0.1875d;
            var open = string.Equals(Prop(props, "open"), "true", StringComparison.OrdinalIgnoreCase);
            var top = string.Equals(Prop(props, "half"), "top", StringComparison.OrdinalIgnoreCase);
            if (!open)
            {
                if (top) AddBox(mesh, x0, y1 - t, z0, x1, y1, z1, f);
                else AddBox(mesh, x0, y0, z0, x1, y0 + t, z1, f);
            }
            else
            {
                var (fx, fz) = FacingVector(Prop(props, "facing"));
                AddMountedPanel(mesh, x, y, z, 1, fx, fz, t, f);
            }

            return true;
        }

        if (id.EndsWith("_door", StringComparison.Ordinal))
        {
            const double t = 0.1875d;
            var open = string.Equals(Prop(props, "open"), "true", StringComparison.OrdinalIgnoreCase);
            var (fx, fz) = FacingVector(Prop(props, "facing"));
            if (open) (fx, fz) = Prop(props, "hinge") == "right" ? (fz, -fx) : (-fz, fx);
            AddMountedPanel(mesh, x, y, z, 1, fx, fz, t, f);
            return true;
        }

        if (id.EndsWith("_carpet", StringComparison.Ordinal))
        {
            AddBox(mesh, x0, y0, z0, x1, y0 + 0.0625d, z1, f);
            return true;
        }

        if (id.EndsWith("_pressure_plate", StringComparison.Ordinal) ||
            id.EndsWith("_button", StringComparison.Ordinal))
        {
            const double t = 0.0625d;
            var face = (Prop(props, "face") ?? "floor").ToLowerInvariant();
            var (fx, fz) = FacingVector(Prop(props, "facing"));
            if (face == "ceiling") AddBox(mesh, x0, y1 - t, z0, x1, y1, z1, f);
            else if (face == "wall" && fx > 0) AddBox(mesh, x1 - t, y0, z0, x1, y1, z1, f);
            else if (face == "wall" && fx < 0) AddBox(mesh, x0, y0, z0, x0 + t, y1, z1, f);
            else if (face == "wall" && fz > 0) AddBox(mesh, x0, y0, z1 - t, x1, y1, z1, f);
            else if (face == "wall") AddBox(mesh, x0, y0, z0, x1, y1, z0 + t, f);
            else AddBox(mesh, x0, y0, z0, x1, y0 + t, z1, f);
            return true;
        }

        if (id is "rail" or "powered_rail" or "detector_rail" or "activator_rail")
        {
            AddBox(mesh, x0, y0, z0, x1, y0 + 0.0625d, z1, f);
            return true;
        }

        if (id is "torch" or "wall_torch" or "soul_torch" or "soul_wall_torch" or "redstone_torch"
            or "redstone_wall_torch")
        {
            AddBox(mesh, x0 + 0.4375d, y0, z0 + 0.4375d, x0 + 0.5625d, y0 + 0.625d, z0 + 0.5625d, f);
            return true;
        }

        if (id == "ladder")
        {
            var (fx, fz) = FacingVector(Prop(props, "facing"));
            AddMountedPanel(mesh, x, y, z, 1, fx, fz, .0625, f);
            return true;
        }

        // 花盆、铁砧、工作台等不到一整格高的方块：按大致尺寸缩小
        var partial = PartialSize(id);
        if (partial is not null)
        {
            var (width, height) = partial.Value;
            var offset = (1d - width) / 2d;
            AddBox(mesh, x0 + offset, y0, z0 + offset, x1 - offset, y0 + height, z1 - offset, f);
            return true;
        }

        if (id == "lily_pad")
        {
            AddBox(mesh, x0, y0, z0, x1, y0 + 0.0625d, z1, f);
            return true;
        }

        // 花草：用两张交叉的竖直面片代替整格方块
        if (IsPlant(id))
        {
            var xc = x0 + 0.5d;
            var zc = z0 + 0.5d;
            mesh.AddQuad(new Point3D(x0, y1, zc), new Point3D(x1, y1, zc),
                new Point3D(x1, y0, zc), new Point3D(x0, y0, zc), f.Side);
            mesh.AddQuad(new Point3D(xc, y1, z0), new Point3D(xc, y1, z1),
                new Point3D(xc, y0, z1), new Point3D(xc, y0, z0), f.Side);
            return true;
        }

        return false;
    }

    private static void AddMountedPanel(MeshBuilder mesh, int x, double y, int z, double height,
        int fx, int fz, double thickness, BlockFaces faces)
    {
        double inset = 1 - thickness;
        AddBox(mesh, x + (fx < 0 ? inset : 0), y, z + (fz < 0 ? inset : 0),
            x + 1 - (fx > 0 ? inset : 0), y + height, z + 1 - (fz > 0 ? inset : 0), faces);
    }

    private int GetBlockId(int x, int y, int z) => _dense is { } dense
        ? dense.Get(x, y, z)
        : _voxels.GetValueOrDefault(VoxelKey(x, y, z));

    private Voxel? FindVoxel(MeshBuilder mesh, int x, int y, int z) => mesh.IsPrototype ? null : _palette[GetBlockId(x, y, z)];


    /// <summary>只有实心的整格方块才挡得住邻居的面；玻璃、树叶、水这类透明方块不算。</summary>
    private bool IsVisibleOpaqueBlockAt(MeshBuilder mesh, int x, int y, int z, int? topLayer) =>
        (topLayer is not { } top || y <= top) && FindVoxel(mesh, x, y, z)?.Opaque == true;

    /// <summary>常见透明方块，参与渲染但不能用来剔除邻居的面。</summary>
    private static bool IsOpaque(string id)
    {
        if (id.Contains("glass", StringComparison.Ordinal)) return false;
        if (id.EndsWith("leaves", StringComparison.Ordinal)) return false;
        return id switch
        {
            "water" or "lava" or "ice" or "frosted_ice" or "slime_block" or "honey_block" or "barrier"
                or "light" or "structure_void" or "tinted_glass" or "cobweb" or "bamboo_sapling" => false,
            _ => true
        };
    }

    /// <summary>不到一整格高的常见方块，返回（水平宽度，高度）。</summary>
    private static (double Width, double Height)? PartialSize(string id)
    {
        if (id.StartsWith("potted_", StringComparison.Ordinal)) return (0.375d, 0.375d);
        if (id == "cake" || id.EndsWith("_candle_cake", StringComparison.Ordinal)) return (1d, 0.5d);
        if (id == "candle" || id.EndsWith("_candle", StringComparison.Ordinal)) return (0.125d, 0.375d);

        return id switch
        {
            "anvil" or "chipped_anvil" or "damaged_anvil" => (1d, 0.625d),
            "flower_pot" => (0.375d, 0.375d),
            "end_rod" => (0.25d, 1d),
            "sea_pickle" => (0.375d, 0.375d),
            "turtle_egg" or "sniffer_egg" => (0.4375d, 0.4375d),
            "dragon_egg" => (0.875d, 0.875d),
            "enchanting_table" => (1d, 0.75d),
            "ender_chest" or "chest" or "trapped_chest" or "barrel" => (1d, 0.875d),
            "grindstone" => (1d, 0.75d),
            "stonecutter" => (1d, 0.5625d),
            "hopper" => (1d, 0.625d),
            "brewing_stand" => (1d, 0.75d),
            "cauldron" or "water_cauldron" or "lava_cauldron" or "powder_snow_cauldron" => (1d, 0.9375d),
            "composter" => (1d, 0.875d),
            "daylight_detector" => (1d, 0.375d),
            "campfire" or "soul_campfire" => (1d, 0.4375d),
            "lectern" => (1d, 0.875d),
            "lantern" or "soul_lantern" or "copper_lantern" => (0.375d, 0.4375d),
            "chain" => (0.125d, 1d),
            _ => null
        };
    }

    private static readonly HashSet<string> PlantIds = new(StringComparer.Ordinal)
    {
        "short_grass", "grass", "fern", "large_fern", "dead_bush", "short_dry_grass", "tall_dry_grass",
        "sugar_cane", "kelp", "kelp_plant", "seagrass", "tall_seagrass", "sweet_berry_bush", "nether_wart",
        "cocoa", "wheat", "carrots", "potatoes", "beetroots", "torchflower", "torchflower_crop",
        "pitcher_plant", "pitcher_crop", "melon_stem", "pumpkin_stem", "bamboo", "bamboo_sapling",
        "brown_mushroom", "red_mushroom", "crimson_fungus", "warped_fungus", "crimson_roots", "warped_roots",
        "nether_sprouts", "spore_blossom", "big_dripleaf", "big_dripleaf_stem", "small_dripleaf",
        "chorus_flower", "chorus_plant", "pink_petals", "wildflowers", "leaf_litter", "bush", "firefly_bush",
        "dandelion", "poppy", "blue_orchid", "allium", "azure_bluet", "red_tulip", "orange_tulip",
        "white_tulip", "pink_tulip", "oxeye_daisy", "cornflower", "lily_of_the_valley", "wither_rose",
        "sunflower", "lilac", "rose_bush", "peony", "vine", "glow_lichen", "cactus_flower"
    };

    private static bool IsPlant(string id) =>
        PlantIds.Contains(id) || id.EndsWith("_sapling", StringComparison.Ordinal);

    private static bool IsSkull(string id) => id.EndsWith("_skull", StringComparison.Ordinal) ||
        id != "piston_head" && id.EndsWith("_head", StringComparison.Ordinal);

    /// <summary>判断方块是否占据完整 1×1×1 空间，用于决定能否剔除相邻面。</summary>
    private static bool IsFullBlock(string id, string? props)
    {
        if (id == "snow") return Math.Clamp(ParseInt(Prop(props, "layers"), 1), 1, 8) >= 8;
        if (id.EndsWith("_slab", StringComparison.Ordinal))
            return string.Equals(Prop(props, "type") ?? Prop(props, "half"), "double",
                StringComparison.OrdinalIgnoreCase);
        if (id == "lily_pad" || IsPlant(id) || PartialSize(id) is not null ||
            id.EndsWith("_sign", StringComparison.Ordinal) || id.EndsWith("_bed", StringComparison.Ordinal) ||
            id.EndsWith("_chain", StringComparison.Ordinal) || id.EndsWith("_banner", StringComparison.Ordinal) ||
            id.EndsWith("copper_chest", StringComparison.Ordinal) || IsSkull(id) || id == "decorated_pot") return false;

        return !(id.EndsWith("_stairs", StringComparison.Ordinal) ||
                 id.EndsWith("_fence_gate", StringComparison.Ordinal) ||
                 id.EndsWith("_fence", StringComparison.Ordinal) ||
                 id.EndsWith("_wall", StringComparison.Ordinal) ||
                 id.EndsWith("_pane", StringComparison.Ordinal) ||
                 id == "iron_bars" ||
                 id.EndsWith("_trapdoor", StringComparison.Ordinal) ||
                 id.EndsWith("_door", StringComparison.Ordinal) ||
                 id.EndsWith("_carpet", StringComparison.Ordinal) ||
                 id.EndsWith("_pressure_plate", StringComparison.Ordinal) ||
                 id.EndsWith("_button", StringComparison.Ordinal) ||
                 id is "rail" or "powered_rail" or "detector_rail" or "activator_rail" ||
                 id is "torch" or "wall_torch" or "soul_torch" or "soul_wall_torch" or "redstone_torch"
                     or "redstone_wall_torch" ||
                 id == "ladder");
    }

    private BlockFaces GetFaces(string id, Dictionary<string, BlockFaces> cache)
    {
        if (cache.TryGetValue(id, out var cached)) return cached;
        var textures = _textures.GetLegacyFaces(id);
        var faces = new BlockFaces(_textures.GetTexture(textures[0]).Uv, _textures.GetTexture(textures[1]).Uv,
            _textures.GetTexture(textures[2]).Uv);
        cache[id] = faces;
        return faces;
    }

    /// <summary>添加一个长方体；上下面使用顶底贴图，四周使用侧面贴图。</summary>
    private static void AddBox(MeshBuilder mesh, double x0, double y0, double z0, double x1, double y1, double z1,
        BlockFaces f)
    {
        mesh.AddQuad(new Point3D(x0, y1, z1), new Point3D(x1, y1, z1),
                new Point3D(x1, y0, z1), new Point3D(x0, y0, z1), f.Side);
        mesh.AddQuad(new Point3D(x1, y1, z0), new Point3D(x0, y1, z0),
                new Point3D(x0, y0, z0), new Point3D(x1, y0, z0), f.Side);
        mesh.AddQuad(new Point3D(x1, y1, z1), new Point3D(x1, y1, z0),
                new Point3D(x1, y0, z0), new Point3D(x1, y0, z1), f.Side);
        mesh.AddQuad(new Point3D(x0, y1, z0), new Point3D(x0, y1, z1),
                new Point3D(x0, y0, z1), new Point3D(x0, y0, z0), f.Side);
        mesh.AddQuad(new Point3D(x0, y1, z0), new Point3D(x1, y1, z0),
                new Point3D(x1, y1, z1), new Point3D(x0, y1, z1), f.Top);
        mesh.AddQuad(new Point3D(x0, y0, z1), new Point3D(x1, y0, z1),
                new Point3D(x1, y0, z0), new Point3D(x0, y0, z0), f.Bottom);
    }

    private static string TrimId(string name)
    {
        var id = name.Trim();
        if (id.StartsWith("minecraft:", StringComparison.OrdinalIgnoreCase)) id = id[10..];
        var cut = id.IndexOfAny(['[', '{']);
        if (cut >= 0) id = id[..cut];
        return id.ToLowerInvariant();
    }

    private static string? Prop(string? properties, string key)
    {
        if (string.IsNullOrEmpty(properties)) return null;
        foreach (var part in properties.Split(','))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (string.Equals(part[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase))
                return part[(eq + 1)..].Trim();
        }

        return null;
    }

    private static int ParseInt(string? value, int fallback) => int.TryParse(value, out var result) ? result : fallback;

    private static (int Dx, int Dz) FacingVector(string? facing) => facing?.ToLowerInvariant() switch
    {
        "north" => (0, -1),
        "south" => (0, 1),
        "west" => (-1, 0),
        "east" => (1, 0),
        _ => (0, 1)
    };

    private void UpdateCamera()
    {
        if (ActualWidth <= 0d || ActualHeight <= 0d) return;
        // FieldOfView 是水平视角，纵向视角随控件宽高比变化
        var tanHorizontal = Math.Tan(_camera.FieldOfView * Math.PI / 360d);
        var tanVertical = tanHorizontal * ActualHeight / ActualWidth;
        // 使用与角度无关的包围范围，让拖动保持用户的缩放比例。
        var distance = Math.Max(_halfHorizontal / Math.Max(0.05d, tanHorizontal),
            _radius / Math.Max(0.05d, tanVertical));
        distance = Math.Max(1d, distance * 1.08d / _zoom);

        _camera.Position = new Point3D(0d, 0d, distance);
        _camera.LookDirection = new Vector3D(0d, 0d, -distance);
        _camera.UpDirection = new Vector3D(0d, 1d, 0d);
        // 近裁剪面跟着模型大小走：原来 distance - radius*2 在靠近/穿模时会把模型切出一个平面
        _camera.NearPlaneDistance = Math.Max(0.05d, Math.Min(1d, _radius * 0.005d));
        _camera.FarPlaneDistance = Math.Max(200d, distance + _radius * 6d + _pan.Length * 2d);
        ScheduleRebuild(cameraOnly: true);
    }

    private void BeginInteraction()
    {
        _resumeSpin = false;
        FinishIntro();
        _spinTimer.Stop();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right) || _dragButton.HasValue) return;
        BeginInteraction();
        Focus();
        _lastPoint = e.GetPosition(this);
        if (CaptureMouse())
        {
            _dragButton = e.ChangedButton;
            if (_dragButton == MouseButton.Right) Cursor = Cursors.SizeAll;
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragButton is not { } button) return;
        var point = e.GetPosition(this);
        Vector delta = point - _lastPoint;
        if (button == MouseButton.Right) PanByPixels(delta);
        else
        {
            _yaw.Angle += delta.X * 0.5d;
            _pitch.Angle = Math.Clamp(_pitch.Angle + delta.Y * 0.4d, -80d, 80d);
            ScheduleRebuild(cameraOnly: true);
        }
        _lastPoint = point;
        e.Handled = true;
    }

    private void PanByPixels(Vector delta)
    {
        if (ActualWidth <= 0d || delta.LengthSquared == 0d) return;
        // Project pointer movement at the orbit target so drag speed follows the zoom.
        double depth = _camera.Position.Z;
        double unitsPerPixel = 2d * depth * Math.Tan(_camera.FieldOfView * Math.PI / 360d) / ActualWidth;
        PanInView(new Vector3D(delta.X, -delta.Y, 0d) * unitsPerPixel);
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragButton != e.ChangedButton) return;
        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        _dragButton = null;
        Cursor = Cursors.Hand;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!IsMouseCaptured && _dragButton.HasValue) EndDrag();
    }

    private void OnViewerKeyDown(object sender, KeyEventArgs e) => HandleKeyDown(e.Key, e);

    private void OnViewerKeyUp(object sender, KeyEventArgs e) => HandleKeyUp(e.Key, e);

    private void HandleKeyDown(Key rawKey, KeyEventArgs e)
    {
        // 中文输入法开启时按键会变成 ImeProcessed，真正按下的键在 ImeProcessedKey 里
        var key = rawKey switch
        {
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.System => e.SystemKey,
            _ => rawKey
        };
        if (key == Key.R)
        {
            if (!e.IsRepeat) ResetView();
            e.Handled = true;
            return;
        }
        if (!TryMapKey(key, out _)) return;
        BeginInteraction();
        _pressedKeys.Add(key);
        _moveTimer.Start();
        e.Handled = true;
    }

    private void HandleKeyUp(Key rawKey, KeyEventArgs e)
    {
        var key = rawKey switch
        {
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.System => e.SystemKey,
            _ => rawKey
        };
        if (!_pressedKeys.Remove(key)) return;
        if (_pressedKeys.Count == 0) _moveTimer.Stop();
        e.Handled = true;
    }

    /// <summary>W/S 前后移动，A/D 横移，Q/E 升降。</summary>
    private static bool TryMapKey(Key key, out Vector3D direction)
    {
        direction = key switch
        {
            Key.W => new Vector3D(0d, 0d, 1d),
            Key.S => new Vector3D(0d, 0d, -1d),
            Key.A => new Vector3D(1d, 0d, 0d),
            Key.D => new Vector3D(-1d, 0d, 0d),
            Key.Q => new Vector3D(0d, 1d, 0d),
            Key.E => new Vector3D(0d, -1d, 0d),
            _ => default
        };
        return direction != default;
    }

    private void ApplyMove()
    {
        if (_panTransform is null) return;
        var move = new Vector3D();
        foreach (var key in _pressedKeys)
            if (TryMapKey(key, out var direction))
                move += direction;
        if (move == default) return;

        var speed = Math.Max(0.05d, _radius * 0.02d);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) speed *= 3d;
        PanInView(move * speed);
    }

    private void PanInView(Vector3D displacement)
    {
        // Right drag and keyboard movement still follow the screen axes at any orbit angle.
        var inverseOrientation = Matrix3D.Identity;
        inverseOrientation.Rotate(new Quaternion(_pitch.Axis, -_pitch.Angle));
        inverseOrientation.Rotate(new Quaternion(_yaw.Axis, -_yaw.Angle));
        SetPan(_pan + inverseOrientation.Transform(displacement));
    }

    private void SetPan(Vector3D pan)
    {
        _pan = pan;
        if (_panTransform is { } transform)
        {
            transform.OffsetX = pan.X;
            transform.OffsetY = pan.Y;
            transform.OffsetZ = pan.Z;
        }
        UpdateCamera();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        BeginInteraction();
        // 不做上限限制，可以一直放大到方块内部，也可以缩到很远看整体
        _zoom = Math.Max(MinZoom, _zoom * (e.Delta > 0 ? 1.15d : 1d / 1.15d));
        UpdateCamera();
        e.Handled = true;
    }

    /// <summary>21 位一轴的坐标打包，取值范围 ±1048576，足够覆盖原理图的局部坐标。</summary>
    private static long VoxelKey(int x, int y, int z) =>
        ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (uint)(z & 0x1FFFFF);

    private static (int X, int Y, int Z) UnpackVoxelKey(long key)
    {
        var x = (int)((key >> 42) & 0x1FFFFF);
        var y = (int)((key >> 21) & 0x1FFFFF);
        var z = (int)(key & 0x1FFFFF);
        if (x >= 0x100000) x -= 0x200000;
        if (y >= 0x100000) y -= 0x200000;
        if (z >= 0x100000) z -= 0x200000;
        return (x, y, z);
    }

    private sealed record Voxel(string Name, string Id, string? Properties, bool Opaque, BlockModel? Model, BlockFaces Faces)
    {
        public bool WholeCube => Opaque && (Model is { UseFastPath: true } || Model is null &&
            (Id is "stone" or "granite" or "diorite" or "andesite" or "dirt" or "sand" or "cobblestone" or "bricks" ||
             Id.EndsWith("_planks", StringComparison.Ordinal) || Id.EndsWith("_concrete", StringComparison.Ordinal)));
    }

    private readonly record struct BlockFaces(Rect Top, Rect Bottom, Rect Side);

    private sealed class MeshBuilder(int capacity = 0)
    {
        private readonly Int32Collection _indices = new(capacity * 6);
        private readonly Point3DCollection _positions = new(capacity * 4);
        private readonly PointCollection _textureCoordinates = new(capacity * 4);

        public bool OverBudget { get; private set; }
        public bool IsPrototype { get; init; }
        public int PositionCount => _positions.Count;

        public void RotateY(int start, double x, double z, double degrees)
        {
            var rotation = Matrix3D.Identity;
            rotation.RotateAt(new Quaternion(new Vector3D(0, 1, 0), degrees), new Point3D(x, 0, z));
            for (int i = start; i < _positions.Count; i++) _positions[i] = rotation.Transform(_positions[i]);
        }

        private bool HasRoom()
        {
            if (_positions.Count < 4 * MaxMeshQuads) return true;
            OverBudget = true;
            return false;
        }

        /// <summary>四个顶点按「左上、右上、右下、左下」传入，贴图坐标随之对应。</summary>
        public void AddQuad(Point3D p0, Point3D p1, Point3D p2, Point3D p3, Rect uv)
        {
            if (!HasRoom()) return;
            var start = _positions.Count;
            _positions.Add(p0);
            _positions.Add(p1);
            _positions.Add(p2);
            _positions.Add(p3);
            _textureCoordinates.Add(new Point(uv.X, uv.Y));
            _textureCoordinates.Add(new Point(uv.Right, uv.Y));
            _textureCoordinates.Add(new Point(uv.Right, uv.Bottom));
            _textureCoordinates.Add(new Point(uv.X, uv.Bottom));
            _indices.Add(start);
            _indices.Add(start + 1);
            _indices.Add(start + 2);
            _indices.Add(start);
            _indices.Add(start + 2);
            _indices.Add(start + 3);
        }

        /// <summary>按模型面添加四边形；UV 是贴图内坐标（按贴图原始像素），映射到贴图集中的对应格子。</summary>
        public void AddQuad(Point3D p0, Point3D p1, Point3D p2, Point3D p3, Point t0, Point t1, Point t2,
            Point t3, TextureAtlas.TextureInfo texture)
        {
            if (!HasRoom()) return;
            var start = _positions.Count;
            _positions.Add(p0);
            _positions.Add(p1);
            _positions.Add(p2);
            _positions.Add(p3);
            _textureCoordinates.Add(ToAtlas(t0));
            _textureCoordinates.Add(ToAtlas(t1));
            _textureCoordinates.Add(ToAtlas(t2));
            _textureCoordinates.Add(ToAtlas(t3));
            _indices.Add(start);
            _indices.Add(start + 1);
            _indices.Add(start + 2);
            _indices.Add(start);
            _indices.Add(start + 2);
            _indices.Add(start + 3);
            return;

            Point ToAtlas(Point uv)
            {
                Point normalized = TextureAtlas.NormalizeModelUv(uv);
                return new Point(texture.Uv.X + normalized.X * texture.Uv.Width, texture.Uv.Y + normalized.Y * texture.Uv.Height);
            }
        }

        public MeshGeometry3D ToMeshGeometry3D()
        {
            _positions.Freeze();
            _textureCoordinates.Freeze();
            _indices.Freeze();
            var geometry = new MeshGeometry3D
            {
                Positions = _positions,
                TextureCoordinates = _textureCoordinates,
                TriangleIndices = _indices
            };
            geometry.Freeze();
            return geometry;
        }
    }
}
