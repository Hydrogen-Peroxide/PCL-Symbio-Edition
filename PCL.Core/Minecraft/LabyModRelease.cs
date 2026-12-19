using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace PCL.Core.Minecraft;

public sealed record LabyModRelease(string Channel, string Version, string CommitReference)
{
    public static IEnumerable<LabyModRelease> ForMinecraft(JsonObject? manifest, string? minecraftVersion)
    {
        if (manifest == null || string.IsNullOrWhiteSpace(minecraftVersion)) yield break;
        // 两个通道独立发布，一个缺失时仍应能安装另一个。
        foreach (var name in new[] { "production", "snapshot" })
        {
            if (manifest[name] is not JsonObject channel ||
                channel["minecraftVersions"] is not JsonArray versions ||
                !versions.OfType<JsonObject>().Any(row => row["version"]?.ToString() == minecraftVersion) ||
                channel["labyModVersion"] is not JsonValue version ||
                channel["commitReference"] is not JsonValue reference) continue;

            var number = version.ToString().Trim();
            var commit = reference.ToString().Trim();
            if (number.Length > 0 && commit.Length > 0) yield return new(name, number, commit);
        }
    }

    public JsonObject ToListEntry() => new()
    {
        ["version"] = Version,
        ["channel"] = Channel,
        ["commitReference"] = CommitReference
    };
}
