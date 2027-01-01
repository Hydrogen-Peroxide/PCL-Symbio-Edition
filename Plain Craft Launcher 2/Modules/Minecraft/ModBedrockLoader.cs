using System;
using System.Collections.Generic;
using PCL.Core.App;
using PCL.Core.App.Localization;

namespace PCL;

/// <summary>
///     基岩版 GDK 便携版的模组加载器选择（参考 BedrockBoot）。
///     BLoader 始终作为底层注入（常驻），为 Xbox 登录和 PreLoader 提供装载基础；
///     可选的加载器只有 LeviLamina：选择后由 BLoader 在游戏入口前拉起它的 PreLoader。
/// </summary>
public static class ModBedrockLoader
{
    public const string Vanilla = "vanilla";
    public const string LeviLamina = "levilamina";

    /// <summary>读取指定版本的加载器；旧版本记录过 BLoader 的按原版处理（BLoader 现在常驻）。</summary>
    public static string GetLoader(string? versionId)
    {
        if (string.IsNullOrEmpty(versionId)) return Vanilla;
        var loaders = Config.Launch.BedrockLoaders;
        if (loaders is null || !loaders.TryGetValue(versionId, out var loader)) return Vanilla;
        return loader == LeviLamina ? LeviLamina : Vanilla;
    }

    /// <summary>保存指定版本的加载器；未选择 LeviLamina 时直接移除记录。</summary>
    public static void SetLoader(string versionId, string loader)
    {
        if (string.IsNullOrEmpty(versionId)) return;
        var loaders = new Dictionary<string, string>(Config.Launch.BedrockLoaders ?? [],
            StringComparer.OrdinalIgnoreCase);
        if (loader == LeviLamina)
            loaders[versionId] = loader;
        else
            loaders.Remove(versionId);
        Config.Launch.BedrockLoaders = loaders;
    }

    /// <summary>加载器的显示名称。</summary>
    public static string GetDisplayName(string loader)
    {
        return loader == LeviLamina
            ? Lang.Text("Bedrock.Loader.LeviLamina")
            : Lang.Text("Bedrock.Loader.Vanilla");
    }
}
