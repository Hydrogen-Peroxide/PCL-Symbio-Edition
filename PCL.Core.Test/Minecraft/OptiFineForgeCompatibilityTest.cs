using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft;

namespace PCL.Core.Test.Minecraft;

[TestClass]
[TestCategory("OfflineCore")]
public class OptiFineForgeCompatibilityTest
{
    [TestMethod]
    [DataRow("NeoForge #118")]
    [DataRow("NeoForge #119")]
    [DataRow("NeoForge 21.4.118")]
    [DataRow("Neo118")]
    [DataRow("Neo119")]
    [DataRow("N/A")]
    [DataRow("Forge #")]
    [DataRow("Forge 2147483648")]
    [DataRow("1e2")]
    [DataRow("invalid.1")]
    public void UnsupportedRequirementsNeverMatchForge(string raw)
    {
        var forge = new Version(11, 15, 1, 118);
        Assert.IsNull(OptiFineForgeCompatibility.Normalize(raw));
        Assert.IsFalse(OptiFineForgeCompatibility.Matches(raw, forge));
    }

    [TestMethod]
    [DataRow("Forge #2318", "11.15.1.2318", true)]
    [DataRow("#2318", "11.15.1.2317", false)]
    [DataRow(" Forge 36.2.39 ", "36.2.39", true)]
    [DataRow("36.2.39", "36.2.40", false)]
    [DataRow("36.2.39", "36.2.39.0", true)]
    [DataRow("36.2.39.0", "36.2.39", true)]
    [DataRow("36.2", "36.2.0.0", true)]
    [DataRow("36.2.39", "36.2.39.1", false)]
    [DataRow("  ", "36.2.39", true)]
    [DataRow(null, "36.2.39", false)]
    public void PreservesForgeRules(string? raw, string version, bool expected)
    {
        Assert.AreEqual(expected, OptiFineForgeCompatibility.Matches(
            OptiFineForgeCompatibility.Normalize(raw), new Version(version)));
    }
}
