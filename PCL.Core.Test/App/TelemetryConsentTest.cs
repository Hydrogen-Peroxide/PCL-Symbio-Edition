using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Essentials;

namespace PCL.Core.Test.App;

[TestClass]
[TestCategory("OfflineCore")]
public class TelemetryConsentTest
{
    [TestMethod]
    public void DeclineOrNoSelectionLeavesBothOptionsOff()
    {
        Assert.AreEqual((false, false), TelemetryConsent.GetSelection(null));
        Assert.AreEqual((false, false), TelemetryConsent.GetSelection([]));
        Assert.AreEqual((false, false), TelemetryConsent.GetSelection([-1, 2]));
    }

    [TestMethod]
    public void EachOptionRequiresItsOwnSelection()
    {
        Assert.AreEqual((true, false), TelemetryConsent.GetSelection([0]));
        Assert.AreEqual((false, true), TelemetryConsent.GetSelection([1]));
        Assert.AreEqual((true, true), TelemetryConsent.GetSelection([0, 1]));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void OnlyAuthorizedEventTypesCanBeSent(bool crashes, bool usage)
    {
        Assert.AreEqual(crashes, TelemetryService.IsEventAllowed("pclse.error.recorded", crashes, usage));
        Assert.AreEqual(usage, TelemetryService.IsEventAllowed("pclse.session.started", crashes, usage));
        Assert.AreEqual(usage, TelemetryService.IsEventAllowed("pclse.performance.summary", crashes, usage));
        Assert.AreEqual(usage, TelemetryService.IsEventAllowed("pclse.game.launch_finished", crashes, usage));
        Assert.IsFalse(TelemetryService.IsEventAllowed(null, crashes, usage));
        Assert.IsFalse(TelemetryService.IsEventAllowed("unknown", crashes, usage));
    }
}
