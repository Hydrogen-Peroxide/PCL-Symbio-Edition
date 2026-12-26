using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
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

    [TestMethod]
    public void SimultaneousLaunchesShareOneReservation()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var attempts = new IDisposable?[24];
        Parallel.For(0, attempts.Length, i =>
        {
            var alias = i % 2 == 0 ? path : path.ToUpperInvariant() + Path.DirectorySeparatorChar;
            attempts[i] = BedrockLaunchGuard.TryReserve(alias, out _);
        });
        var first = attempts.OfType<IDisposable>().Single();
        using var other = BedrockLaunchGuard.TryReserve(path + "-preview", out _);
        Assert.IsNotNull(other);
        first.Dispose();
        using var second = BedrockLaunchGuard.TryReserve(path, out _);
        Assert.IsNotNull(second);
        first.Dispose();
        Assert.IsNull(BedrockLaunchGuard.TryReserve(path, out _));
    }

    [TestMethod]
    public void ATimeoutKeepsItsPidGuardAfterReleasingTheLaunchSlot()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using (var slot = BedrockLaunchGuard.TryReserve(path, out _))
        {
            Assert.IsNotNull(slot);
            BedrockLaunchGuard.Remember(path, Environment.ProcessId);
        }
        Assert.IsNull(BedrockLaunchGuard.TryReserve(path, out var pid));
        Assert.AreEqual(Environment.ProcessId, pid);
        BedrockLaunchGuard.GetRunning(path, (_, _) => false);
        using var retry = BedrockLaunchGuard.TryReserve(path, out _);
        Assert.IsNotNull(retry);
    }
}
