// SPDX-License-Identifier: MPL-2.0
#nullable enable
using PCLLF.WorldPreview.Core.VoxelEngine;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace SchematicKit;

public sealed partial class SchematicViewer3D
{
    private readonly VoxelPreviewSurface _voxelImage = new() { IsHitTestVisible = false };
    private FrameView? _requestedView;
    public VoxelPreviewSurface Surface => _voxelImage;
    public IVoxelFrameRenderer FrameRenderer { get => Surface.Renderer; set => Surface.Renderer = value; }
    public bool PreferMesh { get; init; }
    public bool LightingEnabled
    {
        get => Surface.LightingEnabled;
        set
        {
            if (Surface.LightingEnabled == value) return;
            Surface.LightingEnabled = value;
            _requestedView = null;
            RequestVoxelFrame();
        }
    }

    public bool SmoothLightingEnabled
    {
        get => Surface.SmoothLightingEnabled;
        set
        {
            if (Surface.SmoothLightingEnabled == value) return;
            Surface.SmoothLightingEnabled = value;
            _requestedView = null;
            RequestVoxelFrame();
        }
    }

    private void ShowVoxelView()
    {
        _useVoxelView = true;
        _viewport.Visibility = Visibility.Collapsed;
        if (_voxelImage.Parent is null) ((Grid)Content).Children.Add(_voxelImage);
        RenderOptions.SetBitmapScalingMode(_voxelImage, BitmapScalingMode.NearestNeighbor);
        _voxelImage.Visibility = Visibility.Visible;
    }

    private void RequestVoxelFrame()
    {
        if (_suspended || !_useVoxelView || !IsLoaded || _voxelScene is null || _sceneTransform is null ||
            ActualWidth < 1 || ActualHeight < 1) return;
        var inverse = _sceneTransform.Value;
        if (!inverse.HasInverse) return;
        inverse.Invert();
        double slope = Math.Tan(_camera.FieldOfView * Math.PI / 360);
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = Math.Min(dpi.DpiScaleX, Math.Min(1400 / ActualWidth, 1000 / ActualHeight));
        var eye = inverse.Transform(_camera.Position) - new Vector3D(_bounds.MinX, _bounds.MinY, _bounds.MinZ);
        var next = new FrameView(VoxelMaterialLibrary.P(eye), V(inverse.Transform(new Vector3D(0, 0, -1))),
            V(inverse.Transform(new Vector3D(slope, 0, 0))),
            V(inverse.Transform(new Vector3D(0, slope * ActualHeight / ActualWidth, 0))),
            Math.Max(1, (int)(ActualWidth * scale)), Math.Max(1, (int)(ActualHeight * scale)),
            Math.Min(MaxLayer, _visibleLayer ?? MaxLayer) - MinLayer, (float)_camera.NearPlaneDistance);
        if (_requestedView == next && _voxelImage.Source is not null) return;
        _requestedView = next;
        _voxelImage.Submit(new(_voxelScene.Volume, next, null, VoxelQuality.Full));
    }
}
