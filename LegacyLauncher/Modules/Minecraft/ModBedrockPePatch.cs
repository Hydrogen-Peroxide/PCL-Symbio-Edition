using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using PeNet;

namespace PCL;

/// <summary>
///     用 PE 静态导入把 DLL 写进 Minecraft.Windows.exe 的导入表（对齐 BMCBL / BedrockBoot 的做法）：
///     系统加载器在进程初始化、OEP 之前加载这些 DLL 并执行 DllMain，
///     避免远程线程晚注入时 LeviLamina 在游戏已经运行后才接管内存分配器而崩溃。
///     PeNet 的 AddImports 会新建 .addImp 节并改写导入目录；原始文件头与节后的覆盖数据写进文件尾的还原标记，
///     还原时按标记写回，不必保留整份 exe 备份。
/// </summary>
internal static class ModBedrockPePatch
{
    // PeNet 的 AddImports 固定新建这个节，用来判断文件是否已经被打过导入补丁
    private const string InjectedSectionName = ".addImp";
    private static readonly byte[] MarkerMagic = Encoding.ASCII.GetBytes("PCLPE001");
    private const int TrailerLength = 12; // payloadLength(4) + magic(8)
    private const uint MarkerVersion = 1;
    private const int Pe32PlusMagic = 0x20B;
    private const int SecurityDirectoryIndex = 4;
    private const int DataDirectoryOffset64 = 112;
    private const int SectionHeaderSize = 40;
    private const int MaxImportCount = 256;

    internal sealed record ImportEntry(string Module, string Function);

    private sealed record OriginalLayout(byte[] Header, long OriginalFileLength, long OverlayOffset, byte[] Overlay,
        long SecurityDirectoryEntryOffset);

    private sealed record PatchMarker(byte[] Header, long OriginalFileLength, long OverlayOffset, byte[] Overlay,
        IReadOnlyList<ImportEntry> Imports);

    /// <summary>文件是否带导入补丁（本启动器写的还原标记，或别的工具留下的 .addImp 节）。</summary>
    internal static bool IsPatched(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return false;
            return GetPatchedImports(exePath) is not null || HasInjectedSection(exePath);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读出本启动器打在 exe 上的导入列表；没有还原标记时返回 null。</summary>
    internal static IReadOnlyList<ImportEntry>? GetPatchedImports(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return null;
            using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return ReadMarker(stream)?.Imports;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    ///     让 exe 的导入表正好是要加载的这批 DLL：已打过且一致就跳过；导入集合变了先还原再重打，
    ///     避免在同一个文件上反复追加 .addImp 节。
    /// </summary>
    internal static void EnsurePatched(string exePath, IReadOnlyList<ImportEntry> imports)
    {
        if (imports.Count == 0) return;

        var patched = GetPatchedImports(exePath);
        if (patched is not null)
        {
            if (SameImports(patched, imports)) return;
            if (!Restore(exePath))
                throw new InvalidDataException("游戏主程序上的旧导入补丁无法还原，无法重新写入静态导入。");
        }
        else if (HasInjectedSection(exePath))
        {
            // 只有 .addImp 节、没有我们的还原标记：不是本启动器打的补丁，没法安全还原
            throw new InvalidDataException("游戏主程序已有外部导入补丁，无法再写入 BLoader 静态导入。");
        }

        Patch(exePath, imports);
    }

    /// <summary>按文件尾的还原标记把 exe 恢复成打补丁前的样子（含被剥掉的签名）；没有标记时返回 false。</summary>
    internal static bool Restore(string exePath)
    {
        if (!File.Exists(exePath)) return false;
        try
        {
            using var stream = new FileStream(exePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var marker = ReadMarker(stream);
            if (marker is null) return false;
            if (marker.OriginalFileLength > stream.Length) return false;

            stream.Position = 0;
            stream.Write(marker.Header);
            if (marker.Overlay.Length > 0)
            {
                stream.Position = marker.OverlayOffset;
                stream.Write(marker.Overlay);
            }
            stream.SetLength(marker.OriginalFileLength);
            stream.Flush(true);
            return true;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[Bedrock] 还原游戏主程序导入补丁失败：{exePath}", ModBase.LogLevel.Hint);
            return false;
        }
    }

    private static void Patch(string exePath, IReadOnlyList<ImportEntry> imports)
    {
        var layout = ReadLayout(exePath);
        try
        {
            // 1. 剥掉最后一节之后的覆盖数据（通常是 WIN_CERTIFICATE）并清掉安全目录项：
            //    PeNet 的 AddSection 认为最后一节之后就是文件尾，不剥的话新节的 PointerToRawData 会落在证书上，
            //    加载器读到的就不是导入表而是签名，exe 直接起不来。
            //    PeFile.Dispose 会一并关掉 stream，所以这里单独开一个 using 块。
            using (var stream = new FileStream(exePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                if (layout.Overlay.Length > 0)
                {
                    stream.SetLength(layout.OverlayOffset);
                    stream.Position = layout.SecurityDirectoryEntryOffset;
                    stream.Write(new byte[8]);
                }

                var pe = new PeFile(stream);
                try
                {
                    pe.AddImports(imports
                        .Select(import => new AdditionalImport(import.Module, new List<string> { import.Function }))
                        .ToList());
                    pe.Flush();
                }
                finally
                {
                    pe.Dispose();
                }
            }

            // 2. 文件尾追加还原标记；PE 加载器不关心节后的覆盖数据
            using (var stream = new FileStream(exePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                stream.Position = stream.Length;
                stream.Write(BuildMarker(layout, imports));
                stream.Flush(true);
            }
        }
        catch
        {
            // 打到一半失败：按内存里的原始布局写回去，保证 exe 还能按原版启动
            TryRestoreFromLayout(exePath, layout);
            throw;
        }
    }

    private static OriginalLayout ReadLayout(string exePath)
    {
        using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var fileLength = stream.Length;

        var dos = new byte[0x40];
        stream.ReadExactly(dos);
        if (dos[0] != (byte)'M' || dos[1] != (byte)'Z')
            throw new InvalidDataException("游戏主程序不是有效的 PE 文件。");
        var peOffset = BinaryPrimitives.ReadInt32LittleEndian(dos.AsSpan(0x3C));

        var coff = new byte[24];
        stream.Position = peOffset;
        stream.ReadExactly(coff);
        if (coff[0] != (byte)'P' || coff[1] != (byte)'E' || coff[2] != 0 || coff[3] != 0)
            throw new InvalidDataException("游戏主程序不是有效的 PE 文件。");
        var sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(6));
        var optionalHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(20));

        var optional = new byte[optionalHeaderSize];
        stream.Position = peOffset + 24;
        stream.ReadExactly(optional);
        if (BinaryPrimitives.ReadUInt16LittleEndian(optional) != Pe32PlusMagic)
            throw new InvalidDataException("只支持 64 位（PE32+）游戏主程序。");

        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(60));
        var securityEntryOffset = (long)peOffset + 24 + DataDirectoryOffset64 + SecurityDirectoryIndex * 8;
        if (headerSize == 0 || securityEntryOffset + 8 > headerSize)
            throw new InvalidDataException("游戏主程序的文件头长度异常，无法写入 PE 导入补丁。");

        var sections = new byte[sectionCount * SectionHeaderSize];
        stream.Position = peOffset + 24 + optionalHeaderSize;
        stream.ReadExactly(sections);
        long lastSectionEnd = 0;
        for (var i = 0; i < sectionCount; i++)
        {
            var section = sections.AsSpan(i * SectionHeaderSize, SectionHeaderSize);
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(section[16..]);
            var rawPointer = BinaryPrimitives.ReadUInt32LittleEndian(section[20..]);
            lastSectionEnd = Math.Max(lastSectionEnd, (long)rawPointer + rawSize);
        }

        if (lastSectionEnd <= headerSize || lastSectionEnd > fileLength)
            throw new InvalidDataException("游戏主程序的节表与文件长度不一致，无法写入 PE 导入补丁。");

        var header = new byte[headerSize];
        stream.Position = 0;
        stream.ReadExactly(header);

        var overlayLength = fileLength - lastSectionEnd;
        var overlay = new byte[overlayLength];
        if (overlayLength > 0)
        {
            stream.Position = lastSectionEnd;
            stream.ReadExactly(overlay);
        }

        return new OriginalLayout(header, fileLength, lastSectionEnd, overlay, securityEntryOffset);
    }

    private static void TryRestoreFromLayout(string exePath, OriginalLayout layout)
    {
        try
        {
            using var stream = new FileStream(exePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            stream.Position = 0;
            stream.Write(layout.Header);
            if (layout.Overlay.Length > 0)
            {
                stream.Position = layout.OverlayOffset;
                stream.Write(layout.Overlay);
            }
            stream.SetLength(layout.OriginalFileLength);
            stream.Flush(true);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 回滚游戏主程序导入补丁失败", ModBase.LogLevel.Hint);
        }
    }

    private static bool HasInjectedSection(string exePath)
    {
        try
        {
            using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var pe = new PeFile(stream);
            return pe.ImageSectionHeaders?.Any(section =>
                string.Equals(section.Name, InjectedSectionName, StringComparison.Ordinal)) == true;
        }
        catch
        {
            return false;
        }
    }

    private static bool SameImports(IReadOnlyList<ImportEntry> left, IReadOnlyList<ImportEntry> right)
    {
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i].Module, right[i].Module, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(left[i].Function, right[i].Function, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static byte[] BuildMarker(OriginalLayout layout, IReadOnlyList<ImportEntry> imports)
    {
        byte[] payload;
        using (var buffer = new MemoryStream())
        {
            using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
            {
                writer.Write(MarkerVersion);
                writer.Write((ulong)layout.OriginalFileLength);
                writer.Write(layout.Header.Length);
                writer.Write(layout.Header);
                writer.Write((ulong)layout.OverlayOffset);
                writer.Write(layout.Overlay.Length);
                writer.Write(layout.Overlay);
                writer.Write(imports.Count);
                foreach (var import in imports)
                {
                    writer.Write(import.Module);
                    writer.Write(import.Function);
                }
            }
            payload = buffer.ToArray();
        }

        var result = new byte[payload.Length + TrailerLength];
        payload.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(payload.Length, 4), (uint)payload.Length);
        MarkerMagic.CopyTo(result, payload.Length + 4);
        return result;
    }

    private static PatchMarker? ReadMarker(Stream stream)
    {
        if (stream.Length < TrailerLength) return null;

        var trailer = new byte[TrailerLength];
        stream.Position = stream.Length - TrailerLength;
        stream.ReadExactly(trailer);
        if (!trailer.AsSpan(4, 8).SequenceEqual(MarkerMagic)) return null;

        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(trailer.AsSpan(0, 4));
        if (payloadLength == 0 || payloadLength > stream.Length - TrailerLength) return null;

        var payload = new byte[payloadLength];
        stream.Position = stream.Length - TrailerLength - payloadLength;
        stream.ReadExactly(payload);

        try
        {
            using var reader = new BinaryReader(new MemoryStream(payload));
            if (reader.ReadUInt32() != MarkerVersion) return null;
            var originalFileLength = (long)reader.ReadUInt64();
            if (originalFileLength <= 0 || originalFileLength > stream.Length) return null;
            var headerLength = reader.ReadInt32();
            if (headerLength <= 0 || headerLength > originalFileLength) return null;
            var header = reader.ReadBytes(headerLength);
            if (header.Length != headerLength) return null;
            var overlayOffset = (long)reader.ReadUInt64();
            var overlayLength = reader.ReadInt32();
            if (overlayLength < 0 || overlayOffset < 0 || overlayOffset + overlayLength > originalFileLength)
                return null;
            var overlay = reader.ReadBytes(overlayLength);
            if (overlay.Length != overlayLength) return null;
            var count = reader.ReadInt32();
            if (count < 0 || count > MaxImportCount) return null;
            var imports = new List<ImportEntry>(count);
            for (var i = 0; i < count; i++)
                imports.Add(new ImportEntry(reader.ReadString(), reader.ReadString()));
            return new PatchMarker(header, originalFileLength, overlayOffset, overlay, imports);
        }
        catch
        {
            return null;
        }
    }
}
