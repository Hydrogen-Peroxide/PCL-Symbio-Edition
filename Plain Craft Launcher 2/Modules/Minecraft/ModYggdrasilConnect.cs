using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using PCL.Core.App.Localization;
using PCL.Core.IO.Net;
using PCL.Core.IO.Net.Http;
using PCL.Core.Minecraft.IdentityModel.Extensions.YggdrasilConnect;
using PCL.Core.Minecraft.IdentityModel.OAuth;

namespace PCL;

/// <summary>
///     Yggdrasil Connect（Yggdrasil 的 OpenID Connect 扩展）外置登录支持。
///     移植自上游 PCL CE 的 <c>PCL.Core/Minecraft/Profile/Authentication/YggdrasilConnectProvider.cs</c>，
///     改为沿用本项目以 <see cref="ModProfile" /> 为中心的同步启动流程。
///     <para>流程：读取验证服务器根节点的 <c>feature.openid_configuration_url</c> → 解析 OpenID Discovery →
///     用设备代码流（device code）在浏览器里完成授权 → 拿到令牌并写入档案。</para>
/// </summary>
public static class ModYggdrasilConnect
{
    /// <summary>
    ///     验证服务器根节点里声明 OpenID Discovery 地址的字段名
    /// </summary>
    private const string DiscoveryFeatureKey = "feature.openid_configuration_url";
    public const string LittleSkinRoot = "https://littleskin.cn/api/yggdrasil";
    private const string LittleSkinOAuth = "https://open.littleskin.cn";
    private const string LittleSkinDiscovery = LittleSkinOAuth + "/.well-known/openid-configuration";

    /// <summary>
    ///     Yggdrasil Connect 官方公共客户端 ID 的内置表（按域名），与上游保持一致
    /// </summary>
    private static readonly Dictionary<string, string> BuiltInClientIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["littleskin.cn"] = "1514"
    };

    /// <summary>
    ///     请求的授权范围。缺少 <c>offline_access</c> 时拿不到 refresh_token，档案过期后就只能重新登录
    /// </summary>
    private static readonly string[] RequestedScopes =
    [
        "openid",
        "offline_access",
        "Yggdrasil.PlayerProfiles.Select",
        "Yggdrasil.Server.Join"
    ];

    /// <summary>
    ///     验证服务器信息
    /// </summary>
    /// <param name="AuthServer">authlib 验证服务器地址，以 <c>/authserver</c> 结尾</param>
    /// <param name="Root">验证服务器根地址，用于读取 meta</param>
    /// <param name="Discovery">OpenID Discovery 地址</param>
    /// <param name="ClientId">OAuth 客户端 ID</param>
    public sealed record ServerInfo(string AuthServer, string Root, string Discovery, string ClientId);

    /// <summary>
    ///     登录结果
    /// </summary>
    public sealed record LoginResult(string UserName, string Uuid, string AccessToken, string RefreshToken,
        string ClientToken, long Expires);

    public sealed record PlayerProfile(string Name, string Uuid);

    internal static bool IsLittleSkin(string? server)
    {
        var root = GetRoot(server);
        return string.Equals(root, LittleSkinRoot, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(root, "https://littlesk.in/api/yggdrasil", StringComparison.OrdinalIgnoreCase);
    }

    #region 地址处理

    /// <summary>
    ///     把用户输入的地址规范化为 authlib 验证服务器地址
    /// </summary>
    public static string GetAuthServer(string server)
    {
        var value = (server ?? "").Trim().TrimEnd('/');
        return value.EndsWith("/authserver", StringComparison.OrdinalIgnoreCase) ? value : value + "/authserver";
    }

    /// <summary>
    ///     把用户输入的地址规范化为验证服务器根地址
    /// </summary>
    public static string GetRoot(string? server)
    {
        var value = (server ?? "").Trim().TrimEnd('/');
        return value.EndsWith("/authserver", StringComparison.OrdinalIgnoreCase)
            ? value[..^"/authserver".Length]
            : value;
    }

    /// <summary>
    ///     取得内置的公共客户端 ID
    /// </summary>
    public static string? GetBuiltInClientId(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        return BuiltInClientIds.GetValueOrDefault(host.Trim().TrimEnd('.'));
    }

    #endregion

    #region 探测

    /// <summary>
    ///     探测该验证服务器是否支持 Yggdrasil Connect。不支持时返回 <see langword="null" />。
    /// </summary>
    /// <param name="server">验证服务器地址，可带或不带 <c>/authserver</c></param>
    /// <param name="token">取消令牌</param>
    public static async Task<ServerInfo?> DiscoverAsync(string server, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(server)) return null;
        try
        {
            var root = GetRoot(server);
            if (IsLittleSkin(root))
                return new ServerInfo(GetAuthServer(LittleSkinRoot), LittleSkinRoot, LittleSkinDiscovery,
                    BuiltInClientIds["littleskin.cn"]);
            if (!IsHttps(root) || !Uri.TryCreate(root, UriKind.Absolute, out var rootUri)) return null;

            string? discovery;
            string? serverName = null;
            using (var response = await HttpRequest.Create(root).SendAsync(cancellationToken: token)
                       .ConfigureAwait(false))
            {
                if (!response.IsSuccess) return null;
                var body = await response.AsStringAsync().ConfigureAwait(false);
                var json = ModBase.GetJson(body) as JsonObject;
                if (json is null) return null;
                serverName = json["meta"]?["serverName"]?.ToString();
                discovery = json["meta"]?[DiscoveryFeatureKey]?.ToString()
                            ?? json[DiscoveryFeatureKey]?.ToString();
            }

            if (!IsHttps(discovery)) return null;

            var clientId = GetBuiltInClientId(rootUri.Host);
            if (string.IsNullOrWhiteSpace(clientId))
            {
                using var response = await HttpRequest.Create(discovery!)
                    .SendAsync(cancellationToken: token).ConfigureAwait(false);
                if (!response.IsSuccess) return null;
                var body = await response.AsStringAsync().ConfigureAwait(false);
                var json = ModBase.GetJson(body) as JsonObject;
                clientId = json?["shared_client_id"]?.ToString();
            }

            if (string.IsNullOrWhiteSpace(clientId)) return null;

            ModBase.Log($"[Auth] {rootUri.Host} 支持 Yggdrasil Connect（serverName = {serverName ?? "未知"}）");
            return new ServerInfo(GetAuthServer(server), root, discovery!, clientId!);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Auth] 探测 Yggdrasil Connect 支持失败");
            return null;
        }
    }

    #endregion

    #region 登录

    /// <summary>
    ///     用设备代码流完成一次 Yggdrasil Connect 登录。
    /// </summary>
    /// <param name="info">验证服务器信息</param>
    /// <param name="onDeviceCode">拿到设备代码后的回调，用于提示用户在网页输入授权码并展示验证地址</param>
    /// <param name="token">取消令牌</param>
    public static async Task<LoginResult> LoginAsync(ServerInfo info, Action<DeviceCodeData> onDeviceCode,
        Func<IReadOnlyList<PlayerProfile>, PlayerProfile?> chooseProfile,
        CancellationToken token = default)
    {
        if (IsLittleSkin(info.Root))
        {
            var littleSkinClient = new SimpleOAuthClient(new OAuthClientOptions
            {
                ClientId = info.ClientId,
                RedirectUri = "",
                GetClient = () => NetworkService.GetClient(),
                Headers = new Dictionary<string, string> { ["Accept"] = "application/json" },
                Meta = new EndpointMeta
                {
                    AuthorizeEndpoint = "",
                    DeviceEndpoint = LittleSkinOAuth + "/oauth/device_code",
                    TokenEndpoint = LittleSkinOAuth + "/oauth/token"
                }
            });
            // Minecraft 令牌可通过 Yggdrasil 刷新，因此无需申请长期访问 LittleSkin API 的权限。
            var authorization = await AuthorizeAsync(littleSkinClient,
                ["Yggdrasil.PlayerProfiles.Read", "Yggdrasil.MinecraftToken.Create"], onDeviceCode, token)
                .ConfigureAwait(false);
            return await ExchangeLittleSkinTokenAsync(authorization.AccessToken!, chooseProfile, token)
                .ConfigureAwait(false);
        }

        var client = await CreateClientAsync(info, token).ConfigureAwait(false);
        var result = await AuthorizeAsync(client, RequestedScopes, onDeviceCode, token).ConfigureAwait(false);
        var (name, uuid) = ReadProfileFromIdToken(result.IdToken);
        if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(name))
            throw WebLoginError("InvalidProfile");
        return new LoginResult(name, uuid, result.AccessToken!, result.RefreshToken ?? "", uuid,
            DateTimeOffset.UtcNow.AddSeconds(result.ExpiresIn ?? 3600).ToUnixTimeMilliseconds());
    }

    private static async Task<AuthorizeResult> AuthorizeAsync(IOAuthClient client, string[] scopes,
        Action<DeviceCodeData> onDeviceCode, CancellationToken token)
    {
        var code = await client.GetCodePairAsync(scopes, token).ConfigureAwait(false);
        if (code?.IsError == true)
            throw WebLoginError("Rejected", code.ErrorDescription ?? code.Error);
        if (code is null || string.IsNullOrWhiteSpace(code.DeviceCode) || string.IsNullOrWhiteSpace(code.UserCode) ||
            !IsHttps(code.VerificationUri))
            throw WebLoginError("InvalidResponse");

        var interval = TimeSpan.FromSeconds(Math.Max(1, code.Interval ?? 5));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(code.ExpiresIn ?? 300, 1, 86400)));
        onDeviceCode(code);
        try
        {
            while (true)
            {
                await Task.Delay(interval, deadline.Token).ConfigureAwait(false);
                var result = await client.AuthorizeWithDeviceAsync(code, deadline.Token).ConfigureAwait(false);
                switch (result?.Error)
                {
                    case "authorization_pending":
                        continue;
                    case "slow_down":
                        interval += TimeSpan.FromSeconds(5);
                        continue;
                    case "access_denied":
                        throw WebLoginError("Denied");
                    case "expired_token":
                        throw WebLoginError("Expired");
                    default:
                        if (result?.IsError == true)
                            throw WebLoginError("Rejected", result.ErrorDescription ?? result.Error);
                        if (string.IsNullOrWhiteSpace(result?.AccessToken))
                            throw WebLoginError("InvalidResponse");
                        return result;
                }
            }
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && ex is OperationCanceledException or TimeoutException)
        {
            token.ThrowIfCancellationRequested();
            throw WebLoginError("Expired");
        }
    }

    private static async Task<LoginResult> ExchangeLittleSkinTokenAsync(string accessToken,
        Func<IReadOnlyList<PlayerProfile>, PlayerProfile?> chooseProfile, CancellationToken token)
    {
        var profilesJson = await SendLittleSkinAsync(
            HttpRequest.Create(LittleSkinRoot + "/sessionserver/session/minecraft/profile"), accessToken, token)
            .ConfigureAwait(false);
        if (profilesJson is not JsonArray profiles)
            throw WebLoginError("InvalidResponse");
        if (profiles.Count == 0)
            throw WebLoginError("NoProfiles");

        var players = new List<PlayerProfile>(profiles.Count);
        foreach (var node in profiles)
        {
            if (ReadProfile(node) is not { } player)
                throw WebLoginError("InvalidProfile");
            players.Add(player);
        }

        token.ThrowIfCancellationRequested();
        var selected = players.Count == 1 ? players[0] : chooseProfile(players);
        if (selected is null)
            throw new OperationCanceledException(Lang.Text("Launch.Account.Auth.Cancelled"));
        token.ThrowIfCancellationRequested();

        var payload = new JsonObject { ["uuid"] = selected.Uuid };
        var result = await SendLittleSkinAsync(
            HttpRequest.CreatePost(LittleSkinRoot + "/authserver/oauth")
                .WithContent(new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")),
            accessToken, token).ConfigureAwait(false);
        if (result is not JsonObject login || ReadProfile(login["selectedProfile"]) is not { } issued ||
            issued.Uuid != selected.Uuid || string.IsNullOrWhiteSpace(login["accessToken"]?.ToString()) ||
            string.IsNullOrWhiteSpace(login["clientToken"]?.ToString()))
            throw WebLoginError("InvalidResponse");

        return new LoginResult(issued.Name, issued.Uuid, login["accessToken"]!.ToString(), "",
            login["clientToken"]!.ToString(), 0);
    }

    private static async Task<JsonNode?> SendLittleSkinAsync(HttpRequestMessage request, string accessToken,
        CancellationToken token)
    {
        using var response = await request.WithBearerToken(accessToken).WithHeader("Accept", "application/json")
            .SendAsync(retryTimes: 0, cancellationToken: token).ConfigureAwait(false);
        var body = await response.AsJsonAsync<JsonNode>(cancellationToken: token).ConfigureAwait(false);
        if (!response.IsSuccess || body is JsonObject error &&
            (error.ContainsKey("error") || error["code"]?.ToString() == "403"))
        {
            var detail = (body as JsonObject)?["errorMessage"]?.ToString() ?? response.StatusCode.ToString();
            throw WebLoginError("Rejected", detail);
        }
        return body;
    }

    private static PlayerProfile? ReadProfile(JsonNode? node) =>
        node is JsonObject profile && Guid.TryParseExact(profile["id"]?.ToString(), "N", out var uuid) &&
        profile["name"]?.ToString() is { } name && !string.IsNullOrWhiteSpace(name)
            ? new PlayerProfile(name, uuid.ToString("N"))
            : null;

    internal static bool IsHttps(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo);

    private static InvalidOperationException WebLoginError(string key, params object?[] args) =>
        new(Lang.Text("Launch.Account.Auth.WebLogin." + key, args));

    /// <summary>
    ///     用保存的 refresh_token 静默续期。失败时返回 <see langword="null" />，由调用方回退或提示重新登录。
    /// </summary>
    /// <param name="info">验证服务器信息</param>
    /// <param name="refreshToken">档案里保存的 refresh_token</param>
    /// <param name="fallbackName">令牌里没有角色信息时使用的角色名</param>
    /// <param name="fallbackUuid">令牌里没有角色信息时使用的 UUID</param>
    /// <param name="token">取消令牌</param>
    public static async Task<LoginResult?> TryRefreshAsync(ServerInfo info, string refreshToken,
        string? fallbackName, string? fallbackUuid, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) return null;
        try
        {
            var client = await CreateClientAsync(info, token).ConfigureAwait(false);
            var result = await client.AuthorizeWithSilentAsync(new AuthorizeResult { RefreshToken = refreshToken },
                token).ConfigureAwait(false);
            if (result is null || result.IsError || string.IsNullOrWhiteSpace(result.AccessToken)) return null;

            var (name, uuid) = ReadProfileFromIdToken(result.IdToken);
            if (!string.IsNullOrWhiteSpace(uuid) && !string.Equals(uuid, fallbackUuid, StringComparison.OrdinalIgnoreCase))
                return null;
            if (string.IsNullOrWhiteSpace(uuid)) uuid = fallbackUuid;
            if (string.IsNullOrWhiteSpace(name)) name = fallbackName;
            if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(name)) return null;

            ModBase.Log($"[Auth] Yggdrasil Connect 静默续期成功（{name}）");
            return new LoginResult(name!, uuid!, result.AccessToken!,
                string.IsNullOrWhiteSpace(result.RefreshToken) ? refreshToken : result.RefreshToken,
                uuid!,
                DateTimeOffset.UtcNow.AddSeconds(result.ExpiresIn ?? 3600).ToUnixTimeMilliseconds());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Auth] Yggdrasil Connect 静默续期失败");
            return null;
        }
    }

    private static async Task<YggdrasilClient> CreateClientAsync(ServerInfo info, CancellationToken token)
    {
        var options = new YggdrasilOptions
        {
            OpenIdDiscoveryAddress = info.Discovery,
            ClientId = info.ClientId,
            OnlyDeviceAuthorize = true,
            GetClient = () => NetworkService.GetClient()
        };
        var client = new YggdrasilClient(options);
        await client.InitializeAsync(token).ConfigureAwait(false);
        return client;
    }

    #endregion

    #region 角色信息

    /// <summary>
    ///     从 id_token 的载荷里读取角色信息。载荷只做 Base64 解码、不校验签名：
    ///     令牌是通过 TLS 直接从上一步的 token 端点拿到的，不经过第三方转发。
    /// </summary>
    private static (string? name, string? uuid) ReadProfileFromIdToken(string? idToken)
    {
        if (string.IsNullOrWhiteSpace(idToken)) return (null, null);
        try
        {
            var parts = idToken.Split('.');
            if (parts.Length < 2) return (null, null);
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload))) as JsonObject;
            if (json is null) return (null, null);

            var selected = json["selectedProfile"];
            if (selected is not null)
                return (selected["name"]?.ToString(), selected["id"]?.ToString());

            if (json["availableProfiles"] is JsonArray { Count: > 0 } available)
                return (available[0]?["name"]?.ToString(), available[0]?["id"]?.ToString());

            return (null, null);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Auth] 解析 id_token 失败");
            return (null, null);
        }
    }

    #endregion
}
