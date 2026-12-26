using System;
using System.Globalization;
using System.Numerics;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.ResourceProject.Curseforge;
using PCL.Core.Logging;

namespace PCL.Core.Test.Minecraft.ResourceProject;

[TestClass]
[TestCategory("OfflineCore")]
public class CurseForgeFileRulesTest
{
    [TestMethod]
    [DataRow("9999999", "9999/999")]
    [DataRow("10000000", "10000/0")]
    [DataRow("10000007", "10000/7")]
    [DataRow("10026590", "10026/590")]
    [DataRow("10406712", "10406/712")]
    [DataRow("123456789", "123456/789")]
    [DataRow("9999999999", "9999999/999")]
    [DataRow("12345678901234567001", "12345678901234567/1")]
    public void FallbackGroupsByThousands(string id, string path)
    {
        foreach (var url in new string?[] { null, "", "  \t" })
        {
            var urls = CurseForgeFileRules.DownloadUrls(id, "a + b.jar", url, edge => [edge, edge]);
            CollectionAssert.AreEqual(new[]
            {
                $"https://edge.forgecdn.net/files/{path}/a%20%2B%20b.jar",
                $"https://mediafilez.forgecdn.net/files/{path}/a%20%2B%20b.jar"
            }, urls);
        }
    }

    [TestMethod]
    public void PreservesMirrorPriorityAndExplicitUrl()
    {
        const string name = "SubtleEffects-forge-1.20.1-1.15.3.jar";
        const string mirror = "https://mod.mcimirror.top/files/10026/590/" + name;
        const string edge = "https://edge.forgecdn.net/files/10026/590/" + name;
        const string fallback = "https://mediafilez.forgecdn.net/files/10026/590/" + name;
        CollectionAssert.AreEqual(new[] { mirror, edge, fallback },
            CurseForgeFileRules.DownloadUrls("10026590", name, null, url => [mirror, mirror, url]));
        CollectionAssert.AreEqual(new[] { edge, mirror, fallback },
            CurseForgeFileRules.DownloadUrls("10026590", name, null, url => [url, mirror, url]));

        const string supplied = "https://example.invalid/author/test.jar";
        var explicitUrls = CurseForgeFileRules.DownloadUrls("10026590", "test.jar", supplied, url => [url]);
        CollectionAssert.AreEqual(new[] { supplied }, explicitUrls);
    }

    [TestMethod]
    public void AutomaticDownloadsRequireAvailableFileAndPlatformUrl()
    {
        var file = new JsonObject { ["id"] = 10026590 };
        Assert.IsFalse(CurseForgeFileRules.HasPlatformDownload(file));
        file["downloadUrl"] = "  ";
        Assert.IsFalse(CurseForgeFileRules.HasPlatformDownload(file));
        file["downloadUrl"] = "https://example.invalid/test.jar";
        Assert.IsTrue(CurseForgeFileRules.HasPlatformDownload(file));
        file["isAvailable"] = false;
        Assert.IsFalse(CurseForgeFileRules.HasPlatformDownload(file));
    }

    [TestMethod]
    [DataRow("fileId")]
    [DataRow("id")]
    public void InvalidApiEntriesDoNotHideValidFiles(string key)
    {
        var rows = new JsonArray(new JsonObject { [key] = 10026590 }, null, new JsonObject(),
            new JsonObject { [key] = "bad" }, new JsonObject { [key] = new string('9', 65) },
            new JsonObject { [key] = "4294967296" });
        var ids = CurseForgeFileRules.FilesWithValidIds(rows, key).Select(entry => entry.Id).ToArray();
        CollectionAssert.AreEqual(new BigInteger[] { 10026590, 4294967296 }, ids);
    }

    [TestMethod]
    public void ReportsSkippedRowsOnceWithoutLoggingApiContent()
    {
        var warnings = new System.Collections.Generic.List<string>();
        void Capture(LogLevel level, string message, string? module, Exception? error)
        {
            if (level == LogLevel.Warning && module == "CurseForge") warnings.Add(message);
        }

        LogWrapper.OnLog += Capture;
        try
        {
            var rows = new JsonArray(null, new JsonObject { ["fileId"] = "invalid-payload" },
                new JsonObject { ["fileId"] = 10026590 }, new JsonObject());
            Assert.AreEqual(1, CurseForgeFileRules.FilesWithValidIds(rows, "fileId").Count());
            Assert.AreEqual(1, warnings.Count);
            StringAssert.Contains(warnings[0], "fileId");
            StringAssert.Contains(warnings[0], "3");
            Assert.IsFalse(warnings[0].Contains("invalid-payload"));
            warnings.Clear();
            Assert.AreEqual(1, CurseForgeFileRules.FilesWithValidIds(new JsonArray(new JsonObject { ["id"] = 5 })).Count());
            Assert.AreEqual(0, warnings.Count);
        }
        finally
        {
            LogWrapper.OnLog -= Capture;
        }
    }

    [TestMethod]
    public void RejectsMalformedAndOversizedIds()
    {
        var limit = new string('9', 64);
        Assert.AreEqual(limit, CurseForgeFileRules.ParseId(limit).ToString(CultureInfo.InvariantCulture));
        foreach (var id in new[] { null, "", "1/2", "1,2", "-1", "1e2", " 1", "１２", limit + "0", new string('0', 10000) })
            Assert.ThrowsExactly<FormatException>(() => CurseForgeFileRules.ParseId(id));
    }

    [TestMethod]
    public void CacheKeepsOldReadersCompatibleWithoutLosingLargeIds()
    {
        var project = JsonNode.Parse("""{"CurseForgeFileIds":[10026590]}""")!.AsObject();
        var ids = CurseForgeFileRules.ReadCachedIds(project);
        Assert.AreEqual(new BigInteger(10026590), ids[0]);
        ids.Add(9876543);
        ids.Add(CurseForgeFileRules.ParseId(new string('9', 64)));
        CurseForgeFileRules.WriteCachedIds(project, ids);
        Assert.AreEqual("[10026590,9876543]", project["CurseForgeFileIds"]!.ToJsonString());
        CollectionAssert.AreEqual(ids, CurseForgeFileRules.ReadCachedIds(JsonNode.Parse(project.ToJsonString())!.AsObject()));
        CurseForgeFileRules.WriteCachedIds(project, [10026590]);
        Assert.IsFalse(project.ContainsKey("CurseForgeFileIdsV2"));
    }
}
