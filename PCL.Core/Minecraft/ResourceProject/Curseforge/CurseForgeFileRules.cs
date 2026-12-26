using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Text.Json.Nodes;
using PCL.Core.Utils;

namespace PCL.Core.Minecraft.ResourceProject.Curseforge;

public static class CurseForgeFileRules
{
    // 整合包可以用字符串指定文件 ID，先限制长度和字符集再参与批量请求。
    private static bool TryParseId(string? id, out BigInteger value)
    {
        value = default;
        return id is { Length: > 0 and <= 64 } && id.All(char.IsAsciiDigit) &&
               BigInteger.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    public static BigInteger ParseId(string? id) =>
        TryParseId(id, out var value) ? value : throw new FormatException("CurseForge 文件 ID 必须为 1 至 64 位十进制数字。");

    // 平台返回的索引允许跳过坏数据，整合包清单仍须严格校验，避免静默漏装。
    public static IEnumerable<(JsonObject File, BigInteger Id)> FilesWithValidIds(JsonArray? files, string key = "id")
    {
        if (files is null) yield break;
        foreach (var file in files.OfType<JsonObject>())
        {
            if (TryParseId(file[key]?.ToString(), out var id)) yield return (file, id);
        }
    }

    public static bool HasPlatformDownload(JsonNode file) =>
        file["isAvailable"]?.ToObject<bool>() != false && !string.IsNullOrWhiteSpace(file["downloadUrl"]?.ToString());

    public static List<string> DownloadUrls(string id, string fileName, string? downloadUrl,
        Func<string, List<string>> selectSources)
    {
        var encodedName = WebUtility.UrlEncode(fileName).Replace("+", "%20");
        if (!string.IsNullOrWhiteSpace(downloadUrl))
            return selectSources(downloadUrl.Replace(fileName, encodedName).Replace("+", "%20"));

        // 与 PCL Living Fork #143 一致，CDN 以千为单位分组，末段不补零。
        var fileId = ParseId(id);
        var path = FormattableString.Invariant($"/files/{fileId / 1000}/{fileId % 1000}/{encodedName}");
        var edge = "https://edge.forgecdn.net" + path;
        var urls = selectSources(edge);
        // 部分文件在 edge 返回 404，额外线路仅在用户配置的源均失败后尝试。
        return urls.Contains(edge)
            ? urls.Append("https://mediafilez.forgecdn.net" + path).Distinct().ToList()
            : urls.Distinct().ToList();
    }

    public static List<BigInteger> ReadCachedIds(JsonObject project) =>
        (project["CurseForgeFileIdsV2"] ?? project["CurseForgeFileIds"]) is JsonArray ids
            ? ids.Select(id => ParseId(id?.ToString())).ToList()
            : [];

    public static void WriteCachedIds(JsonObject project, IReadOnlyList<BigInteger> ids)
    {
        // 旧版只能读取 Int32，超出范围时额外保留一份完整的数字列表。
        var legacy = ids.Where(id => id <= int.MaxValue).Select(id => (JsonNode)(int)id).ToArray();
        project["CurseForgeFileIds"] = new JsonArray(legacy);
        if (legacy.Length != ids.Count)
            project["CurseForgeFileIdsV2"] = new JsonArray(ids.Select(id =>
                JsonNode.Parse(id.ToString(CultureInfo.InvariantCulture))).ToArray());
        else
            project.Remove("CurseForgeFileIdsV2");
    }
}
