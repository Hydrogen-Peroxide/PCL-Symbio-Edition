using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.IdentityModel;

namespace PCL.Core.Test.Minecraft;

[TestClass]
[TestCategory("OfflineCore")]
public class MicrosoftLoginClientTest
{
    private const string Device = """{"device_code":"fake-device","user_code":"fake-code","interval":5,"expires_in":900}""";
    private const string Token = """{"access_token":"fake-msa","refresh_token":"fake-refresh"}""";
    private const string Xbox = """{"Token":"fake-xbl","DisplayClaims":{"xui":[{"uhs":"fake-hash"}]}}""";
    private const string Xsts = """{"Token":"fake-xsts"}""";
    private const string Minecraft = """{"access_token":"fake-mc"}""";
    private const string Profile = """{"id":"fake-id","name":"Tester"}""";

    private sealed class Script(params object[] responses) : HttpMessageHandler
    {
        public List<(string Url, string? Body, string? Auth)> Calls { get; } = [];
        public List<int> Delays { get; } = [];
        public int Prompts { get; private set; }
        public MicrosoftLoginResult? Result { get; private set; }
        public Action? OnDelay { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(token);
            Calls.Add((request.RequestUri!.AbsoluteUri, body, request.Headers.Authorization?.ToString()));
            return responses[Calls.Count - 1] switch
            {
                Exception error => throw error,
                HttpResponseMessage response => response,
                string json => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) },
                _ => throw new InvalidOperationException()
            };
        }

        public async Task RunAsync(CancellationToken token = default)
        {
            using var http = new HttpClient(this, disposeHandler: false);
            var client = new MicrosoftLoginClient(http)
            {
                Delay = (duration, cancellation) =>
                {
                    Delays.Add((int)duration.TotalSeconds);
                    OnDelay?.Invoke();
                    cancellation.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }
            };
            var result = await client.LoginAsync("fake-client", (code, _) =>
            {
                Assert.AreEqual("fake-code", code);
                Prompts++;
            }, token);
            Result = result;
            Assert.AreEqual("fake-id", result.Uuid);
            Assert.AreEqual("fake-mc", result.AccessToken);
            Assert.AreEqual("fake-refresh", result.RefreshToken);
        }
    }

    private static HttpResponseMessage Error(int status, string body = "") =>
        new((HttpStatusCode)status) { Content = new StringContent(body) };

    [TestMethod]
    public async Task RetriesOnlyFailedStepWithFreshRequests()
    {
        var refused = new HttpRequestException(HttpRequestError.ConnectionError, "refused",
            new SocketException((int)SocketError.ConnectionRefused));
        using var script = new Script(refused, Error(503), Device, Token, Error(502), Xbox, Xsts, Minecraft,
            Error(500), Profile);
        await script.RunAsync();
        Assert.AreEqual(1, script.Prompts);
        CollectionAssert.AreEqual(new[] { 1, 2, 5, 1, 1 }, script.Delays);
        Assert.AreEqual(script.Calls[0], script.Calls[2]);
        Assert.AreEqual(script.Calls[4], script.Calls[5]);
        StringAssert.Contains(script.Calls[4].Body!, "RpsTicket");
        Assert.IsTrue(script.Calls.Take(8).All(c => c.Auth == null));
        Assert.IsTrue(script.Calls.Skip(8).All(c =>
            c.Auth == "Bearer fake-mc" && c.Url == "https://api.minecraftservices.com/minecraft/profile"));
    }

    [TestMethod]
    public async Task PollingRespectsPendingAndSlowDown()
    {
        using var script = new Script(Device, Error(400, """{"error":"authorization_pending"}"""),
            Error(400, """{"error":"slow_down"}"""), new HttpRequestException(HttpRequestError.NameResolutionError),
            Error(400, """{"error":"authorization_pending"}"""), Token, Xbox, Xsts, Minecraft, Profile);
        await script.RunAsync();
        CollectionAssert.AreEqual(new[] { 5, 5, 10, 10, 10 }, script.Delays);
        Assert.AreEqual(1, script.Prompts);
        Assert.IsTrue(script.Calls.Skip(1).Take(5).All(c => c == script.Calls[1]));
    }

    [TestMethod]
    public async Task HonorsRetryAfterAndStopsAtRetryLimit()
    {
        var limited = Error(429);
        limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
        using var script = new Script(limited, Error(503), Error(503));
        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => script.RunAsync());
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        CollectionAssert.AreEqual(new[] { 7, 2 }, script.Delays);
        Assert.AreEqual(3, script.Calls.Count);
    }

    [TestMethod]
    public async Task LongRetryAfterDoesNotCausePrematureRetry()
    {
        var limited = Error(429);
        limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
        using var script = new Script(limited);
        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => script.RunAsync());
        Assert.AreEqual(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.AreEqual(0, script.Delays.Count);
    }

    [TestMethod]
    [DataRow(400, "authorization_declined")]
    [DataRow(400, "expired_token")]
    [DataRow(401, "invalid_client")]
    [DataRow(403, "access_denied")]
    public async Task RejectionDoesNotRetry(int status, string error)
    {
        using var script = new Script(Device, Error(status, $$"""{"error":"{{error}}"}"""));
        var ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => script.RunAsync());
        Assert.AreEqual((HttpStatusCode)status, ex.StatusCode);
        Assert.AreEqual(2, script.Calls.Count);
    }

    [TestMethod]
    public async Task PollingCannotRetryFasterThanTheServerInterval()
    {
        using var script = new Script(Device.Replace("\"interval\":5", "\"interval\":9"),
            new HttpRequestException(HttpRequestError.ConnectionError, "refused",
                new SocketException((int)SocketError.ConnectionRefused)), Error(429), Token, Xbox, Xsts, Minecraft, Profile);
        await script.RunAsync();
        CollectionAssert.AreEqual(new[] { 9, 9, 9 }, script.Delays);
    }

    [TestMethod]
    public async Task CancelWhileWaitingForAuthorizationStopsPolling()
    {
        using var cts = new CancellationTokenSource();
        using var script = new Script(Device) { OnDelay = cts.Cancel };
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => script.RunAsync(cts.Token));
        Assert.AreEqual(1, script.Calls.Count);
        Assert.AreEqual(1, script.Prompts);
    }

    [TestMethod]
    public async Task RejectExpiredCodeWithoutPrompting()
    {
        using var script = new Script(Device.Replace("900", "0"));
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => script.RunAsync());
        Assert.AreEqual(0, script.Prompts);
        Assert.AreEqual(1, script.Calls.Count);
    }

    [TestMethod]
    public async Task AmbiguousDeviceCodeExchangeIsNotReplayed()
    {
        foreach (var failure in new object[]
                 {
                     new HttpRequestException(HttpRequestError.ResponseEnded),
                     new HttpRequestException(HttpRequestError.ConnectionError, "reset",
                         new SocketException((int)SocketError.ConnectionReset)),
                     new TaskCanceledException(), Error(504)
                 })
        {
            using var script = new Script(Device, failure, Token, Xbox, Xsts, Minecraft, Profile);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => script.RunAsync());
            Assert.AreEqual(2, script.Calls.Count);
            Assert.AreEqual(1, script.Prompts);
        }
    }

    [TestMethod]
    public async Task TransientConnectFailureCanRetryBeforeCodeWasSent()
    {
        using var script = new Script(Device,
            new HttpRequestException(HttpRequestError.ProxyTunnelError, statusCode: HttpStatusCode.BadGateway),
            Token, Xbox, Xsts, Minecraft, Profile);
        await script.RunAsync();
        CollectionAssert.AreEqual(new[] { 5, 5 }, script.Delays);
        Assert.AreEqual(script.Calls[1], script.Calls[2]);
        Assert.AreEqual("Tester", script.Result!.Name);
    }

    [TestMethod]
    public async Task ProxyAuthenticationRequiredDoesNotRetry()
    {
        using var script = new Script(Device, new HttpRequestException(HttpRequestError.ProxyTunnelError,
            statusCode: HttpStatusCode.ProxyAuthenticationRequired));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => script.RunAsync());
        Assert.AreEqual(2, script.Calls.Count);
    }

    [TestMethod]
    public async Task ProfileWithoutNameStillReturnsCapeData()
    {
        const string profile = """{"id":"fake-id","capes":[{"id":"test-cape"}]}""";
        using var script = new Script(Device, Token, Xbox, Xsts, Minecraft, profile);
        await script.RunAsync();
        Assert.IsNull(script.Result!.Name);
        Assert.AreEqual(profile, script.Result.RawJson);
    }

    [TestMethod]
    public async Task CertificateFailureDoesNotRetry()
    {
        using var script = new Script(new HttpRequestException(HttpRequestError.SecureConnectionError));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => script.RunAsync());
        Assert.AreEqual(1, script.Calls.Count);
    }

    [TestMethod]
    public async Task CancelDuringBackoffStopsImmediately()
    {
        using var cts = new CancellationTokenSource();
        using var script = new Script(Error(503)) { OnDelay = cts.Cancel };
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => script.RunAsync(cts.Token));
        Assert.AreEqual(1, script.Calls.Count);
        Assert.AreEqual(0, script.Prompts);
    }
}
