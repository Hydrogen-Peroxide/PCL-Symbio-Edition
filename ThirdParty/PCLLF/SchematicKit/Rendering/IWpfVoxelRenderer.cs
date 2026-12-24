// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Windows.Media;
using PCLLF.WorldPreview.Core.VoxelEngine;

namespace SchematicKit;

/// <summary>Optional WPF frame sink. A null result requests a software frame with identical camera and geometry.</summary>
public interface IWpfVoxelRenderer : IVoxelFrameRenderer, IDisposable
{
    bool Enabled { get; }
    Task<ImageSource?> PresentAsync(IVoxelVolume volume, FrameView view, VoxelQuality quality,
        IVoxelBackground? background, CancellationToken token);
}
