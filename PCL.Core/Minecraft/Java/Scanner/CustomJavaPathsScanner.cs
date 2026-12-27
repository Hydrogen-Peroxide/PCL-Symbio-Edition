using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PCL.Core.App;
using PCL.Core.Logging;

namespace PCL.Core.Minecraft.Java.Scanner;

/// <summary>
///     扫描用户在设置中指定的额外目录。
///     注册表只登记 Oracle 安装器装的 Java，PATH 只有一个 java.exe，
///     大量手动解包的 zip 发行版（Temurin zip、Corretto、自建目录）位于
///     默认扫描范围之外——这是「装了 41 个 JDK 17 却找不到 Java 17」的主因。
/// </summary>
public class CustomJavaPathsScanner : IJavaScanner
{
    private const int MaxSearchDepth = 5;
    private const int MaxResultsPerRoot = 64;

    public void Scan(ICollection<string> results)
    {
        foreach (var raw in _GetRoots())
        {
            try
            {
                var full = Path.GetFullPath(raw);
                if (!Directory.Exists(full)) continue;
                var count = 0;
                _BfsSearch(full, results, ref count);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogWrapper.Debug($"[Java] 自定义扫描目录不可用：{raw}：{ex.Message}");
            }
        }
    }

    internal static List<string> GetRoots()
    {
        var raw = Config.Launch.JavaScanDirs;
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split([';', '；', '\n'], StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<string> _GetRoots() => GetRoots()
        .Where(path => !string.IsNullOrWhiteSpace(path) && !path.StartsWith(@"\\"));

    private static void _BfsSearch(string rootPath, ICollection<string> results, ref int count)
    {
        if (!Directory.Exists(rootPath) || count >= MaxResultsPerRoot) return;

        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((rootPath, 0));

        while (queue.Count > 0 && count < MaxResultsPerRoot)
        {
            var (current, depth) = queue.Dequeue();
            if (depth > MaxSearchDepth || !Directory.Exists(current)) continue;

            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(current))
                {
                    var javaExe = Path.Combine(subDir, "bin", "java.exe");
                    if (File.Exists(javaExe))
                    {
                        // 目录本身可能就是 bin 的父级；同时接受根目录直带 java.exe 的布局
                        results.Add(javaExe);
                        count++;
                        continue;
                    }

                    var rootJava = Path.Combine(subDir, "java.exe");
                    if (File.Exists(rootJava))
                    {
                        results.Add(rootJava);
                        count++;
                        continue;
                    }

                    if (depth + 1 <= MaxSearchDepth)
                        queue.Enqueue((subDir, depth + 1));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
            {
                LogWrapper.Debug($"[Java] 跳过目录 {current}: {ex.Message}");
            }
        }
    }
}
