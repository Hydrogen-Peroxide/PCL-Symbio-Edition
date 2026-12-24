namespace SchematicKit;

public sealed partial class SchematicViewer3D
{
    private readonly record struct RenderBounds(int MinX, int MinY, int MinZ, int MaxX, int MaxY, int MaxZ)
    {
        public long Width => (long)MaxX - MinX + 1;
        public long Height => (long)MaxY - MinY + 1;
        public long Length => (long)MaxZ - MinZ + 1;

        public bool SupportsDenseIndex(int blocks)
        {
            long budget = Math.Min(8_000_000, (long)blocks * 4);
            return Width <= budget && Height <= budget / Width && Length <= budget / (Width * Height);
        }
    }

    private sealed class DenseVoxels(RenderBounds bounds)
    {
        private readonly int _width = (int)bounds.Width;
        private readonly int _length = (int)bounds.Length;
        public int[] Cells { get; } = new int[(int)(bounds.Width * bounds.Height * bounds.Length)];

        public int GetRowOffset(int y, int z) => ((y - bounds.MinY) * _length + z - bounds.MinZ) * _width;

        public void Set(int x, int y, int z, int id) => Cells[GetRowOffset(y, z) + x - bounds.MinX] = id;

        public int Get(int x, int y, int z) =>
            x < bounds.MinX || x > bounds.MaxX || y < bounds.MinY || y > bounds.MaxY ||
            z < bounds.MinZ || z > bounds.MaxZ ? 0 : Cells[GetRowOffset(y, z) + x - bounds.MinX];
    }

    private IEnumerable<SchematicBlock> EnumerateDenseBlocks(CancellationToken cancellationToken)
    {
        var dense = _dense!;
        for (int y = _bounds.MinY; y <= _bounds.MaxY; y++)
        for (int z = _bounds.MinZ; z <= _bounds.MaxZ; z++) {
            cancellationToken.ThrowIfCancellationRequested();
            int offset = dense.GetRowOffset(y, z);
            for (int x = _bounds.MinX; x <= _bounds.MaxX; x++, offset++) {
                if (_palette[dense.Cells[offset]] is { } voxel)
                    yield return new SchematicBlock(x, y, z, voxel.Name, voxel.Properties);
            }
        }
    }

}
