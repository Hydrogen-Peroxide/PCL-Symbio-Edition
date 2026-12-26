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
    public static BigInteger ParseId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64 || id.Any(c => !char.IsAsciiDigit(c)))
            throw new FormatException("CurseForge 文件 ID 必须为 1 至 64 位十进制数字。");

        return BigInteger.Parse(id, NumberStyles.None, CultureInfo.InvariantCulture);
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
        // 部分文件在 edge 返回 404，保留用户选择的镜像优先级并提供另一条官方线路。
        var index = urls.IndexOf(edge);
        if (index >= 0) urls.Insert(index, "https://mediafilez.forgecdn.net" + path);
        return urls.Distinct().ToList();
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
