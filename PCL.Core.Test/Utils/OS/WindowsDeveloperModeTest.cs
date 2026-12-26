using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Utils.OS;

namespace PCL.Core.Test.Utils.OS;

[TestClass]
[TestCategory("OfflineCore")]
public sealed class WindowsDeveloperModeTest
{
    private const string Policy = @"SOFTWARE\Policies\Microsoft\Windows\Appx";
    private const string Local = @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock";

    [TestMethod]
    [DataRow(1, DeveloperModeStatus.Enabled)]
    [DataRow(0, DeveloperModeStatus.Disabled)]
    [DataRow(null, DeveloperModeStatus.Disabled)]
    [DataRow(2, DeveloperModeStatus.Unknown)]
    [DataRow("1", DeveloperModeStatus.Unknown)]
    public void ReadsLocalValueWhenPolicyIsAbsent(object? value, DeveloperModeStatus expected)
    {
        var paths = new List<string>();
        var status = WindowsDeveloperMode.Read((path, name) =>
        {
            if (name == "AllowAllTrustedApps") return null;
            paths.Add(path);
            return path == Local ? value : null;
        });

        Assert.AreEqual(expected, status);
        CollectionAssert.AreEqual(new[] { Policy, Local }, paths);
    }

    [TestMethod]
    [DataRow(1, DeveloperModeStatus.Enabled)]
    [DataRow(0, DeveloperModeStatus.Managed)]
    [DataRow(-1, DeveloperModeStatus.Unknown)]
    [DataRow("0", DeveloperModeStatus.Unknown)]
    public void ExistingPolicyPreventsLocalOverride(object value, DeveloperModeStatus expected)
    {
        var status = WindowsDeveloperMode.Read((path, name) =>
        {
            Assert.AreEqual(Policy, path);
            return value;
        });

        Assert.AreEqual(expected, status);
    }

    [TestMethod]
    [DataRow(null, 1, DeveloperModeStatus.SideloadOnly)]
    [DataRow(1, 0, DeveloperModeStatus.SideloadOnly)]
    [DataRow(0, 1, DeveloperModeStatus.Disabled)]
    public void SideloadingDoesNotImplyDeveloperMode(object? policy, int local, DeveloperModeStatus expected)
    {
        var result = WindowsDeveloperMode.Read((path, name) =>
            name == "AllowAllTrustedApps" ? path == Policy ? policy : local : null);
        Assert.AreEqual(expected, result);
    }

    [TestMethod]
    [DataRow(Policy)]
    [DataRow(Local)]
    public void AccessFailureReturnsUnknown(string failedPath)
    {
        foreach (var error in new Exception[] { new IOException(), new SecurityException(), new UnauthorizedAccessException() })
        {
            var status = WindowsDeveloperMode.Read((path, name) => path == failedPath ? throw error : null);
            Assert.AreEqual(DeveloperModeStatus.Unknown, status, error.GetType().Name);
        }
    }
}
