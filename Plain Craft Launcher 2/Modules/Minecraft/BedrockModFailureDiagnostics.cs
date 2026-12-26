using System.IO;
using PCL.Core.App.Localization;

namespace PCL;

public sealed record BedrockModDisableSuggestion(
    IReadOnlyList<BedrockManagedMod> Mods,
    string Reason);

/// <summary>
///     启动失败后的保守诊断：优先指出注入阶段确认失败的 DLL，其次才推荐日志中出现或最近修改的插件。
/// </summary>
public static class BedrockModFailureDiagnostics
{
    public static BedrockModDisableSuggestion? Suggest(string? gameDirectory,
        IReadOnlyList<string> launchLog)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) return null;
        var mods = ModBedrockManagedMods.Scan(gameDirectory)
            .Where(mod => mod.IsEnabled && !mod.IsRequired)
            .ToList();
        if (mods.Count == 0) return null;

        var confirmed = BedrockLaunchDiagnostics.GetFailures()
            .Select(failure => mods.FirstOrDefault(mod =>
                string.Equals(mod.Path, failure.ModPath, StringComparison.OrdinalIgnoreCase)))
            .Where(mod => mod is not null)
            .Cast<BedrockManagedMod>()
            .Distinct()
            .ToList();
        if (confirmed.Count > 0)
            return new(confirmed, Lang.Text("Bedrock.Launch.ModsFailedExactReason"));

        var named = mods.Where(mod => launchLog.Any(line =>
                line.Contains(mod.Name, StringComparison.OrdinalIgnoreCase) ||
                line.Contains(Path.GetFileName(mod.Path), StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (named.Count > 0)
            return new(named, Lang.Text("Bedrock.Launch.ModsFailedNamedReason"));

        var recent = mods
            .OrderByDescending(mod => mod.LastWriteTime)
            .Take(3)
            .ToList();
        return recent.Count == 0
            ? null
            : new(recent, Lang.Text("Bedrock.Launch.ModsFailedRecentReason"));
    }
}
