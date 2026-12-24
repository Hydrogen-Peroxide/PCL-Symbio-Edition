// SPDX-License-Identifier: MPL-2.0
#nullable enable
namespace PCLLF.WorldPreview.Core.Worker;

/// <summary>Local generator. Each result is a complete immutable chunk and can be displayed immediately.</summary>
public interface IExactChunkSource : IAsyncDisposable
{
    string Status { get; }
    IAsyncEnumerable<ChunkColumnData> GenerateAsync(IReadOnlyList<ChunkKey> keys, CancellationToken token);
}
