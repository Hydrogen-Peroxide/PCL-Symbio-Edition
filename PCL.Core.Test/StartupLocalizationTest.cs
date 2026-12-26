using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Localization;
using PCL.Core.Logging;

namespace PCL.Core.Test;

[TestClass]
[TestCategory("OfflineCore")]
public class StartupLocalizationTest
{
    [TestMethod]
    [DataRow("zh-CN", "致命错误", "导出日志")]
    [DataRow("en-US", "Fatal error", "Export logs")]
    [DataRow("en-GB", "Fatal error", "Export logs")]
    [DataRow("ja-JP", "致命错误", "导出日志")]
    public void FatalDialogPreservesDetailsBeforeApplicationStartup(string locale, string title, string guidance)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(locale);
            var summary = Lang.Text("Config.Error.InvalidFormat.RecoveryMessage", "PROVIDER", "settings.yml", "settings.bak");
            var body = LogService.ComposeFatalMessage(summary, new InvalidOperationException("test failure {42}"));
            Assert.AreEqual(title, Lang.Text("SystemDialog.Fatal.Title"));
            StringAssert.Contains(body, "PROVIDER");
            StringAssert.Contains(body, "settings.yml");
            StringAssert.Contains(body, "settings.bak");
            StringAssert.Contains(body, "test failure {42}");
            StringAssert.Contains(body, guidance);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [TestMethod]
    public void FatalDialogRedactsCredentialsAndKeepsInnerCause()
    {
        var error = new InvalidOperationException("access_token=privateToken", new Exception("Cannot load dictionary"));
        var body = LogService.ComposeFatalMessage("password=privatePassword\nAuthorization: Bearer privateBearer", error);
        StringAssert.Contains(body, "Cannot load dictionary");
        Assert.IsFalse(body.Contains("privateToken"));
        Assert.IsFalse(body.Contains("privatePassword"));
        Assert.IsFalse(body.Contains("privateBearer"));
    }

    [TestMethod]
    [DataRow("""{"password":"private value \"private tail\"","code":401}""")]
    [DataRow("""{"accessToken": "private token","refresh_token":"private refresh"}""")]
    [DataRow("api_key=privateKey")]
    [DataRow("X-API-Key: privateKey")]
    [DataRow("apiSecret='private value'")]
    [DataRow("Authorization: Basic privateData")]
    [DataRow("https://example.invalid/?token=privateToken")]
    public void CredentialsAreHiddenInBothSummaryAndDetails(string input)
    {
        var body = LogService.ComposeFatalMessage($"Summary {input}", new Exception($"Details {input}"));
        Assert.IsFalse(body.Contains("private"));
        StringAssert.Contains(body, "Summary");
        StringAssert.Contains(body, "Details");
        StringAssert.Contains(body, "[redacted]");
    }

    [TestMethod]
    public void FatalDialogHandlesMissingSummaryAndException()
    {
        var body = LogService.ComposeFatalMessage("", null);
        Assert.IsFalse(body.Contains("SystemDialog."));
        StringAssert.Contains(body, Lang.Text("SystemDialog.Error.Unexpected.Message"));
        StringAssert.Contains(Lang.Text("Config.Error.AccessFailed.Message", "Get"), "Get");
    }
}
