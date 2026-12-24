using System.IO;
using fNbt;

namespace SchematicKit;

/// <summary>投影里的单个方块。Properties 保存方块状态（如 <c>facing=east,type=bottom</c>），用于还原楼梯、台阶等形状。</summary>
public readonly record struct SchematicBlock(int X, int Y, int Z, string Name, string? Properties = null);

/// <summary>解析结果：包围盒尺寸与方块列表。解析失败时 <see cref="Error" /> 里是给用户看的原因。</summary>
public sealed class SchematicData
{
    public int Width;
    public int Height;
    public int Length;
    public List<SchematicBlock> Blocks { get; private set; } = [];
    public string? Error;

    public bool IsEmpty => Blocks.Count == 0;

    internal void ReleaseBlockPositions() => Blocks = [];

    /// <summary>方块在三个轴上的实际包围范围；没有方块时返回 false。</summary>
    public bool TryGetBounds(out int minX, out int minY, out int minZ, out int maxX, out int maxY, out int maxZ)
    {
        if (Blocks.Count == 0)
        {
            minX = minY = minZ = maxX = maxY = maxZ = 0;
            return false;
        }

        minX = minY = minZ = int.MaxValue;
        maxX = maxY = maxZ = int.MinValue;
        foreach (var block in Blocks)
        {
            minX = Math.Min(minX, block.X);
            minY = Math.Min(minY, block.Y);
            minZ = Math.Min(minZ, block.Z);
            maxX = Math.Max(maxX, block.X);
            maxY = Math.Max(maxY, block.Y);
            maxZ = Math.Max(maxZ, block.Z);
        }

        return true;
    }
}

/// <summary>投影文件格式。</summary>
public enum SchematicFormat
{
    Unknown,
    Litematic,
    Sponge,
    Structure,
    Mcedit
}

/// <summary>支持的文件扩展名与格式判断。</summary>
public static class SchematicFormats
{
    public static readonly string[] Extensions = [".litematic", ".schem", ".nbt", ".schematic"];

    public static bool IsSchematicFile(string path) => GetFormat(path) != SchematicFormat.Unknown;

    public static SchematicFormat GetFormat(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".litematic" => SchematicFormat.Litematic,
            ".schem" => SchematicFormat.Sponge,
            ".nbt" => SchematicFormat.Structure,
            ".schematic" => SchematicFormat.Mcedit,
            _ => SchematicFormat.Unknown
        };
    }
}

/// <summary>
///     只读的投影解析器：把 .litematic / .schem / .nbt 转换成方块列表，不修改原文件。
///     旧版 .schematic（MCEdit）暂不支持，会通过
///     <see cref="SchematicData.Error" /> 说明原因。
/// </summary>
public static class SchematicParser
{
    private const int MaxSpongeVolume = 8_000_000;
    private const int MaxLitematicVolume = 64_000_000;
    private const int MaxPackedBlocks = 2_000_000;
    private const int MaxStructureBlocks = 500_000;

    private readonly record struct PaletteState(string Name, string? Properties)
    {
        public bool IsSolid { get; } = IsSolidName(Name);
    }

    /// <summary>读取文件并提取方块列表；任何异常都会转成 <see cref="SchematicData.Error" />，不向外抛。</summary>
    internal static SchematicData Read(NbtCompound root, SchematicFormat format, CancellationToken token, long? blockHint = null)
    {
        var data = new SchematicData();
        try
        {
            switch (format)
            {
                case SchematicFormat.Litematic:
                    ReadLitematic(root, data, token, blockHint);
                    break;
                case SchematicFormat.Sponge:
                    ReadSchem(root, data, token);
                    break;
                case SchematicFormat.Structure:
                    ReadStructure(root, data, token);
                    break;
                case SchematicFormat.Mcedit:
                    data.Error = "MCEdit/WorldEdit 旧版 schematic 暂不支持预览";
                    break;
                default:
                    data.Error = "不支持的原理图格式";
                    break;
            }

            // 原实现直接使用文件头里写的尺寸，多区域 litematic 会被最后一个区域覆盖。
            // 这里统一按实际方块重新算包围盒，尺寸与 3D 预览的取景才会一致。
            if (data.TryGetBounds(out var minX, out var minY, out var minZ, out var maxX, out var maxY, out var maxZ))
            {
                data.Width = maxX - minX + 1;
                data.Height = maxY - minY + 1;
                data.Length = maxZ - minZ + 1;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            data.ReleaseBlockPositions();
            data.Error = ex.Message;
            SchematicOptions.Log(ex, "解析投影方块失败");
        }

        return data;
    }

    private static void ReadStructure(NbtCompound root, SchematicData data, CancellationToken token)
    {

        var size = root.Get<NbtList>("size");
        if (size is null || size.Count < 3) return;
        data.Length = size[0].IntValue;
        data.Height = size[1].IntValue;
        data.Width = size[2].IntValue;

        var palette = root.Get<NbtList>("palette");
        var blocks = root.Get<NbtList>("blocks");
        if (palette is null || blocks is null) return;

        var states = new PaletteState[palette.Count];
        for (var i = 0; i < palette.Count; i++)
            states[i] = ReadPaletteEntry(palette[i]);

        foreach (var tag in blocks)
        {
            token.ThrowIfCancellationRequested();
            if (tag is not NbtCompound block) continue;
            var pos = block.Get<NbtList>("pos");
            var state = block.Get<NbtInt>("state");
            if (pos is null || pos.Count < 3 || state is null) continue;

            var x = pos[0].IntValue;
            var y = pos[1].IntValue;
            var z = pos[2].IntValue;
            var stateIndex = state.Value;
            if (stateIndex < 0 || stateIndex >= states.Length) continue;

            AddBlock(data, x, y, z, states[stateIndex], MaxStructureBlocks);
        }
    }

    private static void ReadSchem(NbtCompound root, SchematicData data, CancellationToken token)
    {
        root = root.Get<NbtCompound>("Schematic") ?? root;
        data.Width = root.Get<NbtShort>("Width")?.Value ?? 0;
        data.Height = root.Get<NbtShort>("Height")?.Value ?? 0;
        data.Length = root.Get<NbtShort>("Length")?.Value ?? 0;
        Volume(data.Width, data.Height, data.Length, MaxSpongeVolume);
        var blocks = root.Get<NbtCompound>("Blocks");
        var palette = (blocks ?? root).Get<NbtCompound>("Palette");
        var bytes = (blocks?.Get<NbtByteArray>("Data") ?? root.Get<NbtByteArray>("BlockData"))?.Value;
        if (palette is null || bytes is null) throw new InvalidDataException("投影文件缺少 Sponge 方块数据。");

        var states = new Dictionary<int, PaletteState>();
        foreach (var tag in palette)
            if (tag is NbtInt index && index.Value >= 0) states.Add(index.Value, SplitState(tag.Name ?? ""));
        int offset = 0;
        for (int y = 0; y < data.Height; y++)
        for (int z = 0; z < data.Length; z++)
        for (int x = 0; x < data.Width; x++)
        {
            token.ThrowIfCancellationRequested();
            if (!states.TryGetValue(ReadVarInt(bytes, ref offset), out var state))
                throw new InvalidDataException("Sponge 方块状态索引无效。");
            AddBlock(data, x, y, z, state, MaxPackedBlocks);
        }
    }

    private static void ReadLitematic(NbtCompound root, SchematicData data, CancellationToken token, long? blockHint)
    {

        var regions = root.Get<NbtCompound>("Regions");
        if (regions is null) return;

        long totalVolume = 0;
        foreach (var regionTag in regions)
        {
            token.ThrowIfCancellationRequested();
            if (regionTag is not NbtCompound region) continue;
            var sizeTag = region.Get<NbtCompound>("Size");
            var paletteTag = region.Get<NbtList>("BlockStatePalette");
            var statesTag = region.Get<NbtLongArray>("BlockStates");
            if (sizeTag is null || paletteTag is null || statesTag is null) continue;

            // Litematica 的 Size 可能带符号（部分版本用负数表示包围盒方向），取绝对值
            var signedX = sizeTag.Get<NbtInt>("x")?.Value ?? 0;
            var signedY = sizeTag.Get<NbtInt>("y")?.Value ?? 0;
            var signedZ = sizeTag.Get<NbtInt>("z")?.Value ?? 0;
            var sizeX = Math.Abs(signedX);
            var sizeY = Math.Abs(signedY);
            var sizeZ = Math.Abs(signedZ);
            if (sizeX == 0 || sizeY == 0 || sizeZ == 0) continue;

            // 多区域原理图用 Position 作为局部坐标原点，叠加后各区域才能对齐
            var positionTag = region.Get<NbtCompound>("Position");
            var posX = positionTag?.Get<NbtInt>("x")?.Value ?? 0;
            var posY = positionTag?.Get<NbtInt>("y")?.Value ?? 0;
            var posZ = positionTag?.Get<NbtInt>("z")?.Value ?? 0;
            if (signedX < 0) posX = checked(posX + signedX + 1);
            if (signedY < 0) posY = checked(posY + signedY + 1);
            if (signedZ < 0) posZ = checked(posZ + signedZ + 1);
            int volume = Volume(sizeX, sizeY, sizeZ, MaxLitematicVolume);
            totalVolume += volume;
            if (totalVolume > MaxLitematicVolume) throw new InvalidDataException("投影区域总格数超过预览上限。");

            var states = new PaletteState[paletteTag.Count];
            for (var i = 0; i < paletteTag.Count; i++)
                states[i] = ReadPaletteEntry(paletteTag[i]);

            var bits = Math.Max(2, (int)Math.Ceiling(Math.Log2(Math.Max(1, paletteTag.Count))));
            var values = statesTag.Value;
            if (values.LongLength * 64 < (long)volume * bits) throw new InvalidDataException("投影方块状态数据不完整。");

            var mask = (1UL << bits) - 1;
            bool zeroIsAir = states.Length > 0 && !states[0].IsSolid;
            var nextCancellationCheck = 0;
            for (var index = 0; index < volume;)
            {
                if (index >= nextCancellationCheck) {
                    token.ThrowIfCancellationRequested();
                    nextCancellationCheck = index + 4096;
                }
                long bitIndex = (long)index * bits;
                var word = (int)(bitIndex >> 6);
                var shift = (int)(bitIndex & 63);
                int remaining = 64 - shift;
                var value = (ulong)values[word] >> shift;
                if (zeroIsAir && value == 0 && remaining >= bits) {
                    // 跨打包字的状态可能在下一个字有非零位，只跳过当前字里完整的空气状态。
                    index += remaining / bits;
                    continue;
                }
                if (remaining < bits) value |= (ulong)values[word + 1] << remaining;
                var stateIndex = (int)(value & mask);
                if ((uint)stateIndex < (uint)states.Length && states[stateIndex].IsSolid) {
                    // Only trust the size hint after decoding a substantial number of solid blocks.
                    // Keep normal list growth for missing, stale or out-of-range metadata.
                    if (data.Blocks.Count == 131072 && blockHint is > 262144 and <= MaxPackedBlocks && blockHint <= totalVolume)
                        data.Blocks.EnsureCapacity((int)blockHint.Value);
                    int row = index / sizeX;
                    AddBlock(data, checked(posX + index % sizeX), checked(posY + row / sizeZ),
                        checked(posZ + row % sizeZ), states[stateIndex], MaxPackedBlocks);
                }
                index++;
            }
        }
    }

    private static int Volume(int x, int y, int z, int maxVolume)
    {
        if (x <= 0 || y <= 0 || z <= 0 || (long)x * y > maxVolume / z)
            throw new InvalidDataException("投影尺寸超过预览上限。");
        return x * y * z;
    }

    private static void AddBlock(SchematicData data, int x, int y, int z, PaletteState state, int maxBlocks)
    {
        if (!state.IsSolid) return;
        if (x is < -1_000_000 or > 1_000_000 || y is < -1_000_000 or > 1_000_000 || z is < -1_000_000 or > 1_000_000 ||
            data.Blocks.Count >= maxBlocks) throw new InvalidDataException("方块数量或坐标超过预览上限。");
        data.Blocks.Add(new SchematicBlock(x, y, z, state.Name, state.Properties));
    }

    private static int ReadVarInt(byte[] data, ref int offset)
    {
        int value = 0;
        for (int shift = 0; shift <= 28 && offset < data.Length; shift += 7) {
            int next = data[offset++];
            if (shift == 28 && next > 7) break;
            value |= (next & 0x7f) << shift;
            if (next < 128) return value;
        }
        throw new InvalidDataException("Sponge 方块数据不完整。");
    }

    private static PaletteState ReadPaletteEntry(NbtTag? tag)
    {
        if (tag is not NbtCompound entry) return new PaletteState("minecraft:stone", null);
        var name = entry.Get<NbtString>("Name")?.Value ?? "minecraft:stone";
        var properties = entry.Get<NbtCompound>("Properties");
        if (properties is null) return new PaletteState(name, null);

        var parts = new List<string>();
        foreach (var child in properties)
            if (child is NbtString value)
                parts.Add(child.Name + "=" + value.Value);
        return new PaletteState(name, parts.Count == 0 ? null : string.Join(",", parts));
    }

    /// <summary>把 Sponge 的调色板键名拆成方块名与状态串。</summary>
    private static PaletteState SplitState(string raw)
    {
        var open = raw.IndexOf('[');
        if (open < 0 || !raw.EndsWith("]", StringComparison.Ordinal)) return new PaletteState(raw, null);
        return new PaletteState(raw[..open], raw[(open + 1)..^1]);
    }

    private static bool IsSolidName(string name)
    {
        if (name.Length == 0) return false;
        var id = name.AsSpan();
        var cut = id.IndexOfAny('[', '{');
        if (cut >= 0) id = id[..cut];
        id = id.Trim();
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (id.StartsWith("minecraft:", comparison)) id = id["minecraft:".Length..];
        // oak_stairs 这类实心方块名也包含 air，必须按完整 ID 匹配。
        return !id.Equals("air", comparison) && !id.Equals("cave_air", comparison) &&
               !id.Equals("void_air", comparison) && !id.Equals("structure_void", comparison);
    }
}
