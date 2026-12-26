using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.App.Localization;

namespace PCL.Core.Minecraft.IdentityModel;

public sealed class MicrosoftLoginClient(HttpClient http)
{
    private const string OAuth = "https://login.microsoftonline.com/consumers/oauth2/v2.0/";
    private const string Scope = "XboxLive.signin offline_access";
    private const int MaxRetries = 2;
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public async Task<(string Uuid, string Name, string AccessToken, string RefreshToken)> LoginAsync(
        string clientId, Action<string, string> showCode, CancellationToken cancellationToken)
    {
        var device = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, OAuth + "devicecode")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["scope"] = Scope
            })
        }, cancellationToken);

        var deviceCode = Required(device["device_code"]);
        var interval = Math.Max(5, device["interval"]?.GetValue<int>() ?? 5);
        var expires = device["expires_in"]?.GetValue<int>() ?? 900;
        JsonObject token;
        using (var polling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            if (expires <= 0) throw new TimeoutException(Lang.Text("Launch.Account.Auth.WebLogin.Expired"));
            polling.CancelAfter(TimeSpan.FromSeconds(expires));
            cancellationToken.ThrowIfCancellationRequested();
            showCode(Required(device["user_code"]), device["verification_uri"]?.ToString() ?? "https://microsoft.com/devicelogin");
            try
            {
                token = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, OAuth + "token")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                        ["client_id"] = clientId,
                        ["device_code"] = deviceCode,
                        ["scope"] = Scope
                    })
                }, polling.Token, TimeSpan.FromSeconds(interval));
            }
            catch (OperationCanceledException) when (polling.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(Lang.Text("Launch.Account.Auth.WebLogin.Expired"));
            }
        }

        var access = Required(token["access_token"]);
        var xbl = await PostAsync("https://user.auth.xboxlive.com/user/authenticate", new
        {
            Properties = new { AuthMethod = "RPS", SiteName = "user.auth.xboxlive.com", RpsTicket = $"d={access}" },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT"
        }, cancellationToken);
        var xblToken = Required(xbl["Token"]);
        var userHash = Required(xbl["DisplayClaims"]?["xui"]?[0]?["uhs"]);
        var xsts = await PostAsync("https://xsts.auth.xboxlive.com/xsts/authorize", new
        {
            Properties = new { SandboxId = "RETAIL", UserTokens = new[] { xblToken } },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT"
        }, cancellationToken);
        var xstsToken = Required(xsts["Token"]);
        var mc = await PostAsync("https://api.minecraftservices.com/authentication/login_with_xbox",
            new { identityToken = $"XBL3.0 x={userHash};{xstsToken}" }, cancellationToken);
        var mcToken = Required(mc["access_token"]);
        var profile = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get,
            "https://api.minecraftservices.com/minecraft/profile")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", mcToken) }
        }, cancellationToken);

        return (Required(profile["id"]), Required(profile["name"]), mcToken, token["refresh_token"]?.ToString() ?? "");
    }

    private static string Required(JsonNode? value) =>
        value?.ToString() is { Length: > 0 } text ? text :
            throw new InvalidOperationException(Lang.Text("Launch.Account.Microsoft.Error.OperationFailed"));

    private Task<JsonObject> PostAsync<T>(string url, T body, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(body);
        return SendAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }, cancellationToken);
    }

    private async Task<JsonObject> SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken,
        TimeSpan? pollInterval = null)
    {
        var wait = pollInterval ?? TimeSpan.Zero;
        var failures = 0;
        while (true)
        {
            if (wait > TimeSpan.Zero) await Delay(wait, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // 每次重建请求和正文，重试只发生在失败的步骤，不重新打开浏览器或写入账号。
            using var request = createRequest();
            var backoff = TimeSpan.FromSeconds(1 << failures);
            try
            {
                using var response = await http.SendAsync(request, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (failures < MaxRetries && IsTransient(response.StatusCode))
                {
                    var retry = response.Headers.RetryAfter;
                    var after = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
                    // 服务端要求长时间等待时直接报告错误，避免提前重试。
                    if (after > TimeSpan.FromSeconds(30)) response.EnsureSuccessStatusCode();
                    if (after > backoff) backoff = after.Value;
                }
                else
                {
                    var body = await ReadResponseAsync(response, cancellationToken);
                    var error = body["error"]?.ToString();
                    if (pollInterval is { } interval && error is ("authorization_pending" or "slow_down") &&
                        response.StatusCode is (HttpStatusCode.BadRequest or HttpStatusCode.OK))
                    {
                        // RFC 8628：等待用户确认不计入失败次数，降速要求对所有后续轮询生效。
                        if (error == "slow_down") interval += TimeSpan.FromSeconds(5);
                        pollInterval = wait = interval;
                        failures = 0;
                        continue;
                    }
                    if (!response.IsSuccessStatusCode || error != null)
                    {
                        var detail = body["error_description"]?.ToString() ?? body["errorMessage"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(detail)) throw new InvalidOperationException(detail);
                        response.EnsureSuccessStatusCode();
                        throw new InvalidOperationException(Lang.Text("Launch.Account.Microsoft.Error.OperationFailed"));
                    }
                    return body;
                }
            }
            catch (HttpRequestException ex) when (cancellationToken.IsCancellationRequested)
            {
                // 自定义 DNS 解析器可能将取消包装为网络错误。
                throw new OperationCanceledException(null, ex, cancellationToken);
            }
            catch (HttpRequestException ex) when (failures < MaxRetries &&
                ex.StatusCode is null && ex.InnerException is not System.Security.Authentication.AuthenticationException &&
                ex.HttpRequestError is (HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or
                    HttpRequestError.ResponseEnded or HttpRequestError.Unknown))
            {
                // 自定义 DNS 回退失败时，连接处理器也会抛出未指定错误类型的 HttpRequestException。
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && failures < MaxRetries)
            {
                if (pollInterval is { } interval) pollInterval = interval * 2;
            }

            failures++;
            wait = pollInterval > backoff ? pollInterval.Value : backoff;
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or
        HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static async Task<JsonObject> ReadResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonNode.Parse(content)?.AsObject() ?? new JsonObject();
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            response.EnsureSuccessStatusCode();
            throw;
        }
    }
}
