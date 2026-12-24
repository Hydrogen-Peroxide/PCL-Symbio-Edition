using System.IO;
using System.IO.Compression;
using System.Text;

namespace PCL;

internal static class InstanceLogReader
{
    internal const int RowLimit = 5000;
    private const int ByteLimit = 4 * 1024 * 1024;
    internal sealed record Row(long Number, string Text, string Prefix, string Message, GameLogLevel Kind);
    internal record struct Cursor(long Offset, long Length, long Created, long Modified, long Number, GameLogLevel Last, bool Partial);
    internal sealed record Batch(Cursor Next, List<Row> Rows, bool Reset, bool Truncated);

    internal static Batch? Read(string path, Cursor previous, CancellationToken token)
    {
        var file = new FileInfo(path);
        long length = file.Length;
        long created = file.CreationTimeUtc.Ticks;
        long modified = file.LastWriteTimeUtc.Ticks;
        if (previous.Created == created && previous.Modified == modified && previous.Length == length)
            return null;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        bool gzip = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        bool reset = gzip || previous.Created != created || length <= previous.Length;
        long start = reset ? 0 : previous.Offset;
        bool truncated = length - start > ByteLimit && !gzip;
        byte[] bytes;
        if (gzip)
        {
            using var archive = new GZipStream(stream, CompressionMode.Decompress);
            bytes = ReadArchive(archive, token, out truncated);
        }
        else
        {
            if (truncated)
            {
                start = length - ByteLimit;
                reset = true;
            }
            stream.Position = start;
            bytes = new byte[(int)(length - start)];
            stream.ReadExactly(bytes);
        }

        var rows = new List<Row>();
        long number = reset ? 0 : previous.Number;
        var kind = reset ? GameLogLevel.Info : previous.Last;
        int pos = 0;
        if (truncated)
        {
            int first = Array.IndexOf(bytes, (byte)'\n');
            if (first >= 0) pos = first + 1;
        }
        // 爆发输出时只为最后一屏历史分配行对象，前面的行只需追踪级别和行号。
        int total = bytes.AsSpan(pos).Count((byte)'\n');
        if (pos < bytes.Length && bytes[^1] != '\n') total++;
        long skipThrough = number + total - RowLimit;
        truncated |= total > RowLimit;
        bool partial = false;
        long offset = length;
        while (pos < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            int end = Array.IndexOf(bytes, (byte)'\n', pos);
            if (end < 0)
            {
                end = bytes.Length;
                // 下次从未写完的行首重读，兼容半个 UTF-8 字符和分批写入的堆栈。
                if (!gzip && end - pos < ByteLimit)
                {
                    partial = true;
                    offset = start + pos;
                }
            }
            int count = end - pos;
            if (count > 0 && bytes[end - 1] == '\r') count--;
            string text = Encoding.UTF8.GetString(bytes, pos, count);
            if (pos == 0 && start == 0) text = text.TrimStart('\uFEFF');
            kind = GameLogHeader.Parse(text, kind);
            if (++number <= skipThrough)
            {
                pos = end + 1;
                continue;
            }
            int prefix = text.StartsWith('[') ? text.IndexOf(']') + 1 : 0;
            if (prefix > 64) prefix = 0;
            rows.Add(new Row(number, text, text[..prefix], text[prefix..], kind));
            pos = end + 1;
        }
        return new Batch(new Cursor(offset, length, created, modified, partial ? number - 1 : number, kind, partial),
            rows, reset, truncated);
    }

    private static byte[] ReadArchive(Stream archive, CancellationToken token, out bool truncated)
    {
        // 只保留尾部，避免大体积压缩日志占满启动器内存。
        byte[] buffer = new byte[ByteLimit];
        int total = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int index = total % ByteLimit;
            int read = archive.Read(buffer, index, Math.Min(65536, ByteLimit - index));
            if (read == 0) break;
            total += read;
            if (total > 64 * 1024 * 1024) throw new LogTooLargeException();
        }
        truncated = total > ByteLimit;
        if (!truncated) return buffer[..total];
        int split = total % ByteLimit;
        return [.. buffer.AsSpan(split), .. buffer.AsSpan(0, split)];
    }

    internal sealed class LogTooLargeException : IOException
    {
    }
}
