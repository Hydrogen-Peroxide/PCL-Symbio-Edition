using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.IO.Net;

// 同一启动器的多个安装任务会共享依赖库和资源目录，锁必须覆盖临时文件的创建、清理与最终落盘。
public sealed class DownloadPathLock : IDisposable
{
    private sealed class Entry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal int Users;
    }

    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;
    private Entry? _entry;

    private DownloadPathLock(string path, Entry entry)
    {
        _path = path;
        _entry = entry;
    }

    public static async Task<DownloadPathLock> AcquireAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = ResolveKey(path);
        Entry entry;
        lock (Entries)
        {
            if (!Entries.TryGetValue(key, out entry!)) Entries.Add(key, entry = new Entry());
            entry.Users++;
        }

        try
        {
            await entry.Gate.WaitAsync(token).ConfigureAwait(false);
            return new DownloadPathLock(key, entry);
        }
        catch
        {
            ReleaseReference(key, entry);
            throw;
        }
    }

    private static string ResolveKey(string path)
    {
        // 目标通常尚未创建，需沿已有祖先解析目录联接和符号链接。只将解析结果用于加锁。
        var fullPath = Path.GetFullPath(path);
        for (var depth = 0; depth < 40; depth++)
        {
            FileSystemInfo? item = new FileInfo(fullPath);
            while (item != null)
            {
                if (item.Exists && item.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    item.ResolveLinkTarget(true) is { } target)
                {
                    fullPath = item.FullName == fullPath ? target.FullName :
                        Path.Combine(target.FullName, Path.GetRelativePath(item.FullName, fullPath));
                    break;
                }

                item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent;
            }
            if (item is null) return fullPath;
        }
        throw new IOException("下载路径中的符号链接层数过多。");
    }

    public void Dispose()
    {
        var entry = Interlocked.Exchange(ref _entry, null);
        if (entry is null) return;
        entry.Gate.Release();
        ReleaseReference(_path, entry);
    }

    private static void ReleaseReference(string key, Entry entry)
    {
        lock (Entries)
        {
            // 等待者也持有引用，避免前一个任务刚退出时为同一路径创建第二把锁。
            if (--entry.Users != 0) return;
            Entries.Remove(key);
            entry.Gate.Dispose();
        }
    }
}
