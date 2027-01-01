using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace PCL;

/// <summary>
///     BLoader（https://github.com/Chlna6666/BLoader，GPL-3.0）的随启动器分发与释放。
///     BLoader.dll 以资源形式内置于启动器，首次选用时释放到
///     .minecraft\bedrock\loaders\BLoader\版本\，校验 SHA-256 后再部署到游戏目录并静态导入 exe。
/// </summary>
internal static class ModBedrockBLoader
{
    internal const string Version = "0.2.136";

    private const string DllName = "BLoader.dll";
    private const string EmbeddedDll = "Resources/BLoader/BLoader.dll";

    // 发布 DLL 的 SHA-256，来自上游 manifest.json；释放后校验，避免使用损坏或被替换的文件
    private const string DllSha256 = "DB61BAE7542A05B2923141A6E9A604C7A93B2D9A0E99CD46D15216A02AA3259F";

    /// <summary>BLoader 部署目录：.minecraft\bedrock\loaders\BLoader\版本\。</summary>
    internal static string GetInstallDirectory() => Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, ".minecraft", "bedrock", "loaders", "BLoader", Version);

    internal static string GetDllPath() => Path.Combine(GetInstallDirectory(), DllName);

    /// <summary>BLoader 读取的配置文件，与 DLL 放在同一目录。</summary>
    internal static string GetConfigPath() => Path.Combine(GetInstallDirectory(), "config.json");

    internal static bool IsInstalled() => HashMatches(GetDllPath(), DllSha256);

    /// <summary>BLoader 的调试控制台开关（config.json 的 enable_debug_console）。</summary>
    internal static bool IsDebugConsoleEnabled()
    {
        try
        {
            var path = GetConfigPath();
            if (!File.Exists(path)) return false;
            return JsonNode.Parse(File.ReadAllText(path))?["enable_debug_console"]?.GetValue<bool>() == true;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 读取 BLoader 配置失败", ModBase.LogLevel.Debug);
            return false;
        }
    }

    /// <summary>写入 BLoader 的调试控制台开关，保留 config.json 里的其他配置。</summary>
    internal static void SetDebugConsoleEnabled(bool enabled)
    {
        var path = GetConfigPath();
        Directory.CreateDirectory(GetInstallDirectory());
        JsonObject config;
        try
        {
            config = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch (Exception ex)
        {
            // 配置损坏时重建一份，至少保证开关可用
            ModBase.Log(ex, "[Bedrock] 解析 BLoader 配置失败，将重建配置", ModBase.LogLevel.Debug);
            config = new JsonObject();
        }

        config["enable_debug_console"] = enabled;
        File.WriteAllText(path, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        ModBase.Log($"[Bedrock] BLoader 调试控制台已{(enabled ? "开启" : "关闭")}", ModBase.LogLevel.Normal);
    }

    /// <summary>
    ///     静态导入后 BLoader 随游戏主程序加载，它按 DLL 所在目录（也就是 exe 目录）读取 config.json，
    ///     这里把启动器管理的开关同步过去；BLoader 自己写进那份配置的其他字段保持不动。
    /// </summary>
    internal static void SyncConfigTo(string exeDirectory)
    {
        try
        {
            var source = GetConfigPath();
            if (!File.Exists(source)) return;
            var target = Path.Combine(exeDirectory, "config.json");
            if (!File.Exists(target))
            {
                File.Copy(source, target, true);
                return;
            }

            if (JsonNode.Parse(File.ReadAllText(source)) is not JsonObject sourceConfig ||
                JsonNode.Parse(File.ReadAllText(target)) is not JsonObject targetConfig)
                return;

            var changed = false;
            foreach (var key in ManagedConfigKeys)
            {
                if (!sourceConfig.TryGetPropertyValue(key, out var value)) continue;
                if (targetConfig.TryGetPropertyValue(key, out var existing) && JsonNode.DeepEquals(existing, value))
                    continue;
                targetConfig[key] = value?.DeepClone();
                changed = true;
            }

            if (changed)
                File.WriteAllText(target, targetConfig.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            // 配置同步失败只影响调试控制台开关，不阻止启动
            ModBase.Log(ex, "[Bedrock] 同步 BLoader 配置失败", ModBase.LogLevel.Debug);
        }
    }

    // 启动器负责写入的配置项；其余字段属于 BLoader 自己
    private static readonly string[] ManagedConfigKeys = ["enable_debug_console"];

    /// <summary>
    ///     确保 BLoader.dll 已释放且校验通过；文件缺失或损坏时从启动器内置资源重建。
    ///     失败会抛出异常，由调用方决定是否退回原版启动。
    /// </summary>
    internal static string EnsureInstalled(CancellationToken token = default)
    {
        var dllPath = GetDllPath();
        if (IsInstalled()) return dllPath;

        Directory.CreateDirectory(GetInstallDirectory());
        var tempPath = dllPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            token.ThrowIfCancellationRequested();
            var resource = ModBase.GetResourceStream(EmbeddedDll)
                           ?? throw new FileNotFoundException("启动器未内置 BLoader.dll。", EmbeddedDll);

            using (resource)
            using (var output = File.Create(tempPath))
                resource.CopyTo(output);

            token.ThrowIfCancellationRequested();
            if (!HashMatches(tempPath, DllSha256))
                throw new InvalidDataException("启动器内置的 BLoader.dll 校验失败，已取消加载。");

            File.Move(tempPath, dllPath, true);
            ModBase.Log($"[Bedrock] 已从启动器资源释放 BLoader {Version}: {dllPath}", ModBase.LogLevel.Normal);
            return dllPath;
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private static bool HashMatches(string path, string expected)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expected,
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时文件清理失败不影响释放结果
        }
    }
}
