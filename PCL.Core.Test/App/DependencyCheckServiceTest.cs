using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Tools;

namespace PCL.Core.Test.App;

[TestClass]
public class DependencyCheckServiceTest
{
    [TestMethod]
    [TestCategory("OfflineCore")]
    public void WorkingDecoderSkipsStorePrompt()
    {
        var decoded = false;
        var prompt = DependencyCheckService.ShouldOfferWebpExtension(sample =>
        {
            Span<byte> header = stackalloc byte[12];
            sample.ReadExactly(header);
            Assert.IsTrue(header[..4].SequenceEqual("RIFF"u8));
            Assert.IsTrue(header[8..].SequenceEqual("WEBP"u8));
            decoded = true;
        }, ex => Assert.Fail(ex.ToString()));

        Assert.IsTrue(decoded);
        Assert.IsFalse(prompt);
    }

    [TestMethod]
    [TestCategory("OfflineCore")]
    [DataRow(unchecked((int)0x88982F50))]
    [DataRow(unchecked((int)0x88982F07))]
    public void MissingDecoderPromptsEvenWhenWpfWrapsTheError(int hresult)
    {
        var error = new NotSupportedException("WPF", new COMException("WIC", hresult));
        Assert.IsTrue(DependencyCheckService.ShouldOfferWebpExtension(
            _ => throw error, ex => Assert.Fail(ex.ToString())));
    }

    [TestMethod]
    [TestCategory("OfflineCore")]
    public void InconclusiveFailureIsReportedWithoutPrompting()
    {
        foreach (var error in new Exception[]
                 {
                     new NotSupportedException(), new InvalidOperationException(),
                     new COMException("Access denied", unchecked((int)0x80070005))
                 })
        {
            Exception? reported = null;
            var prompt = DependencyCheckService.ShouldOfferWebpExtension(
                _ => throw error, ex => reported = ex);
            Assert.IsFalse(prompt);
            Assert.AreSame(error, reported);
        }
    }

    [TestMethod]
    public async Task WebpSampleDecodesOnWindowsWithWebpSupport()
    {
        // 与启动时一样在线程池上验证 WIC，未安装解码器的环境不参与此集成测试。
        var prompt = await Task.Run(() => DependencyCheckService.ShouldOfferWebpExtension(
            DependencyCheckService.DecodeWebp, ex => Assert.Fail(ex.ToString())));
        if (prompt) Assert.Inconclusive("本机没有可用的 WebP 解码器。");
    }
}
