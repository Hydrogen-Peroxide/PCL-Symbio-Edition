using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PCL;

/// <summary>RS v2 的根目录 PNG 保存到实例元数据中，不覆盖游戏文件。</summary>
internal static class BedrockInstanceIcon
{
    internal const string FileName = "pack_icon.png";
    private const long MaxBytes = 2 * 1024 * 1024;
    private const int MaxEdge = 1024;

    internal static byte[]? ReadZipIcon(string archivePath)
    {
        using var archive = System.IO.Compression.ZipFile.OpenRead(archivePath);
        var entry = archive.GetEntry(FileName);
        if (entry is null || entry.Length is <= 0 or > MaxBytes) return null;
        using var input = entry.Open();
        using var buffer = new MemoryStream((int)entry.Length);
        var chunk = new byte[8192];
        int count;
        while ((count = input.Read(chunk)) > 0)
        {
            if (buffer.Length + count > MaxBytes) return null;
            buffer.Write(chunk, 0, count);
        }
        var data = buffer.ToArray();
        return IsPng(data) ? data : null;
    }

    // 图标只从字节解码，不让包内路径或扩展名决定实际加载的图片格式。
    private static bool IsPng(byte[] data)
    {
        ReadOnlySpan<byte> header = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!data.AsSpan().StartsWith(header))
            throw new InvalidDataException($"The {FileName} file must be a PNG image.");
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth is <= 0 or > MaxEdge || frame.PixelHeight is <= 0 or > MaxEdge)
                throw new InvalidDataException($"The {FileName} dimensions are unsupported ({frame.PixelWidth}×{frame.PixelHeight}).");
            frame.Freeze();
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or
                                       System.Runtime.InteropServices.COMException or OverflowException)
        {
            throw new InvalidDataException($"The {FileName} could not be decoded.", ex);
        }
    }

    internal static void Validate(string path)
    {
        if (new FileInfo(path).Length is <= 0 or > MaxBytes)
            throw new InvalidDataException($"PNG icon exceeds the size limit ({MaxBytes} bytes).");
        IsPng(File.ReadAllBytes(path));
    }

    internal static ImageSource? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new MemoryStream(File.ReadAllBytes(path), writable: false);
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
                                       FileFormatException or ArgumentException or
                                       System.Runtime.InteropServices.COMException or OverflowException)
        {
            ModBase.Log(ex, $"[Bedrock] 读取实例图标失败：{path}", ModBase.LogLevel.Debug);
            return null;
        }
    }

    internal static void CopyPackIcon(string archivePath, string versionId)
    {
        var path = GetWriteTarget(ModBedrockInstance.VersionsDirectory, versionId);
        if (path is not null)
            try
            {
                var data = ReadZipIcon(archivePath);
                if (data is null) return;
                var replacement = path + ".pcl-icon.tmp";
                try
                {
                    File.WriteAllBytes(replacement, data);
                    Validate(replacement);
                    File.Move(replacement, path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(replacement)) File.Delete(replacement);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                ModBase.Log(ex, $"[Bedrock] 保存整合包图标失败：{versionId}", ModBase.LogLevel.Debug);
            }
    }

    internal static string? GetPath(string versionsDirectory, string versionId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(versionId) || versionId.IndexOfAny(['\\', '/']) >= 0)
                return null;
            var folder = ModBedrockInstance.GetInstanceFolder(versionsDirectory, versionId);
            if (string.IsNullOrWhiteSpace(folder)) return null;
            var path = Path.Combine(folder, FileName);
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ModBase.Log(ex, $"[Bedrock] 定位实例图标失败：{versionId}", ModBase.LogLevel.Debug);
            return null;
        }
    }

    /// <summary>导入时图标还没有落盘：实例目录存在即可写入，不能用 GetPath 的存在性检查。</summary>
    private static string? GetWriteTarget(string versionsDirectory, string versionId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(versionId) || versionId.IndexOfAny(['\\', '/']) >= 0)
                return null;
            var folder = ModBedrockInstance.GetInstanceFolder(versionsDirectory, versionId);
            if (string.IsNullOrWhiteSpace(folder)) return null;
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ModBase.Log(ex, $"[Bedrock] 定位实例图标目录失败：{versionId}", ModBase.LogLevel.Debug);
            return null;
        }
    }
}
