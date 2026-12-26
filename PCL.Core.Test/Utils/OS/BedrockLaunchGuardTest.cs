using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Utils.OS;

namespace PCL.Core.Test.Utils.OS;

[TestClass]
[TestCategory("OfflineCore")]
public class BedrockLaunchGuardTest
{
    [TestMethod]
    public void TimedOutInstanceIsBlockedOnlyUntilItsProcessExits()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        BedrockLaunchGuard.Remember(path, 101);
        Assert.IsNull(BedrockLaunchGuard.GetRunning(path + "-preview", (_, _) => true));
        Assert.AreEqual(101, BedrockLaunchGuard.GetRunning(path.ToUpperInvariant() + Path.DirectorySeparatorChar,
            (pid, _) => pid == 101));
        Assert.IsNull(BedrockLaunchGuard.GetRunning(path, (_, _) => false));
        Assert.IsNull(BedrockLaunchGuard.GetRunning(path, (_, _) => true));
    }
}
