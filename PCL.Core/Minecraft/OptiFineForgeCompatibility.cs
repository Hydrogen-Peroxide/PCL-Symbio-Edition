using System;
using System.Globalization;

namespace PCL.Core.Minecraft;

public static class OptiFineForgeCompatibility
{
    // 两个源的 forge 字段都可能包含 NeoForge #118，不能从加载器名称中间删除 Forge。
    public static string? Normalize(string? raw)
    {
        if (raw is null) return null;
        var value = raw.Trim();
        if (value.Length == 0) return string.Empty;
        if (value.StartsWith("Forge ", StringComparison.OrdinalIgnoreCase))
            value = value["Forge ".Length..].TrimStart();
        if (value.StartsWith('#')) value = value[1..].TrimStart();
        return TryRevision(value, out _) || Version.TryParse(value, out _) ? value : null;
    }

    public static bool Matches(string? requirement, Version? forge)
    {
        if (forge is null || requirement is null) return false;
        var value = requirement.Trim();
        if (value.Length == 0) return true;
        if (TryRevision(value, out var revision)) return forge.Revision == revision;
        return Version.TryParse(value, out var version) && forge == version;
    }

    private static bool TryRevision(string value, out int revision) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out revision);
}
