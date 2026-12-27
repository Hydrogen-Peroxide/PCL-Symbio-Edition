using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using PCL.Core.Utils.Secret;

namespace PCL;

/// <summary>
///     基岩版 Xbox 账号的本地存档：多账号列表 + 当前选中的账号。
///     Xbox 的访问令牌只有几小时有效期，因此真正保存的是 refresh_token，
///     需要时才续期。这样重启启动器后仍能把同一个账号注入游戏进程，
///     而不会像只有内存会话时那样退回系统 Xbox 账号。
/// </summary>
internal static class ModBedrockAccounts
{
    private static readonly object Sync = new();
    private static readonly HttpClient AvatarHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };
    private static List<Entry>? accounts;
    private static string? activeXuid;
    internal static event Action<Entry>? AvatarChanged;

    /// <summary>单个基岩版账号。令牌一律加密后落盘。</summary>
    internal sealed class Entry
    {
        [JsonPropertyName("xuid")] public string Xuid { get; set; } = "";

        [JsonPropertyName("gamertag")] public string Gamertag { get; set; } = "";

        [JsonPropertyName("avatar_url")] public string AvatarUrl { get; set; } = "";

        internal volatile BitmapSource? Avatar;
        internal bool AvatarLoading;
        internal DateTimeOffset RetryAvatarAfter;
        internal BLoaderXUserBridge.Session? PendingAvatarRefresh;

        /// <summary>EncryptHelper 加密后的 refresh_token；为空表示只能使用缓存会话。</summary>
        [JsonPropertyName("refresh_token")]
        public string ProtectedRefreshToken { get; set; } = "";

        /// <summary>加密后的缓存会话，命中时可以直接启动，不必每次都续期。</summary>
        [JsonPropertyName("session")]
        public string ProtectedSession { get; set; } = "";

        /// <summary>缓存会话的过期时间（Unix 秒）。</summary>
        [JsonPropertyName("session_expires_at")]
        public long SessionExpiresAt { get; set; }

        /// <summary>
        ///     加密后的 SISU 中间凭证。它是「只用 Minecraft for Android 凭证」这条链路下
        ///     唯一还能免登录续期的东西：凭它可以直接重签 XSTS，不需要 MSA 令牌。
        /// </summary>
        [JsonPropertyName("credential")]
        public string ProtectedCredential { get; set; } = "";

        /// <summary>中间凭证的过期时间（Unix 秒）。</summary>
        [JsonPropertyName("credential_expires_at")]
        public long CredentialExpiresAt { get; set; }
    }

    private sealed class Store
    {
        [JsonPropertyName("active")] public string? Active { get; set; }

        [JsonPropertyName("accounts")] public List<Entry> Accounts { get; set; } = [];
    }

    private static string StorePath =>
        Path.Combine(ModBase.pathAppdataConfig, "bedrock-accounts.json");

    /// <summary>全部已保存账号（按添加顺序）。</summary>
    internal static IReadOnlyList<Entry> All
    {
        get
        {
            EnsureLoaded();
            lock (Sync) return accounts!.ToArray();
        }
    }

    internal static string? ActiveXuid
    {
        get
        {
            EnsureLoaded();
            lock (Sync) return activeXuid;
        }
    }

    internal static Entry? Active
    {
        get
        {
            EnsureLoaded();
            lock (Sync) return accounts!.FirstOrDefault(x => x.Xuid == activeXuid) ?? accounts!.FirstOrDefault();
        }
    }

    internal static bool IsActive(Entry entry) => entry.Xuid == Active?.Xuid;

    private static void EnsureLoaded()
    {
        lock (Sync)
        {
            if (accounts is not null) return;
            try
            {
                if (File.Exists(StorePath))
                {
                    var store = JsonSerializer.Deserialize<Store>(File.ReadAllText(StorePath));
                    accounts = store?.Accounts ?? [];
                    activeXuid = store?.Active;
                }
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "读取基岩版账号存档失败，本次按无账号启动", ModBase.LogLevel.Debug);
            }

            accounts ??= [];
            // 去掉没有 XUID 的脏数据，避免生成无名卡片
            accounts.RemoveAll(x => string.IsNullOrWhiteSpace(x.Xuid));
            if (accounts.All(x => x.Xuid != activeXuid))
                activeXuid = accounts.FirstOrDefault()?.Xuid;
        }
    }

    private static void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var store = new Store { Active = activeXuid, Accounts = accounts ?? [] };
            File.WriteAllText(StorePath,
                JsonSerializer.Serialize(store, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "保存基岩版账号存档失败", ModBase.LogLevel.Hint,
                userSummary: "基岩版账号保存失败，下次启动可能需要重新登录。");
        }
    }

    /// <summary>登录成功后登记账号，并设为当前账号。</summary>
    internal static Entry SaveLogin(BLoaderXUserLogin.LoginResult result)
    {
        EnsureLoaded();
        var session = result.Session;
        Entry entry;
        lock (Sync)
        {
            entry = accounts!.FirstOrDefault(x => x.Xuid == session.XblXuid);
            if (entry is null)
            {
                entry = new Entry { Xuid = session.XblXuid };
                accounts.Add(entry);
            }

            entry.Gamertag = session.XblGamertag;
            if (!string.IsNullOrWhiteSpace(result.RefreshToken))
                entry.ProtectedRefreshToken = EncryptHelper.SecretEncrypt(result.RefreshToken);
            CacheSession(entry, session);
            CacheCredential(entry, result.Credential);
            activeXuid = entry.Xuid;
            Save();
        }

        return entry;
    }

    internal static void QueueAvatar(Entry entry, BLoaderXUserBridge.Session? session = null, bool refresh = false)
    {
        var path = AvatarPath(entry);
        if (path is null) return;
        lock (Sync)
        {
            if (accounts?.Contains(entry) != true) return;
            if (entry.AvatarLoading)
            {
                if (refresh) entry.PendingAvatarRefresh = session;
                return;
            }
            if (!refresh && (entry.Avatar is not null || DateTimeOffset.UtcNow < entry.RetryAvatarAfter)) return;
            entry.AvatarLoading = true;
        }
        _ = Task.Run(() => LoadAvatarAsync(entry, path, session, refresh));
    }

    private static string? AvatarPath(Entry entry) =>
        entry.Xuid.Length <= 20 && ulong.TryParse(entry.Xuid, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? Path.Combine(ModBase.pathAppdataConfig, "XboxAvatars", entry.Xuid + ".img") : null;

    private static async Task LoadAvatarAsync(Entry entry, string path, BLoaderXUserBridge.Session? session, bool refresh)
    {
        try
        {
            if (entry.Avatar is null && File.Exists(path))
            {
                try
                {
                    using var cached = File.OpenRead(path);
                    if (PublishAvatar(entry, DecodeAvatar(cached)) && !refresh) return;
                }
                catch (Exception ex) when (ex is IOException or FormatException or NotSupportedException)
                {
                    ModBase.Log(ex, "[Bedrock] 读取 Xbox 头像缓存失败", ModBase.LogLevel.Debug);
                }
            }

            var url = entry.AvatarUrl;
            session ??= BLoaderXUserBridge.CurrentSession is { } current && current.XblXuid == entry.Xuid
                ? current : ReadCachedSession(entry);
            if (session is { } profileSession && profileSession.XblXuid == entry.Xuid &&
                long.TryParse(profileSession.XblTokenExpiryEpoch, out var expires) &&
                expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    url = await BLoaderXUserLogin.GetGameDisplayPicAsync(profileSession, timeout.Token)
                        .ConfigureAwait(false) ?? url;
                }
                catch (Exception ex)
                {
                    ModBase.Log(ex, "[Bedrock] 查询 Xbox 头像地址失败", ModBase.LogLevel.Debug);
                }
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;

            var bytes = await AvatarHttp.GetByteArrayAsync(uri).ConfigureAwait(false);
            using var stream = new MemoryStream(bytes);
            var image = DecodeAvatar(stream);
            lock (Sync)
            {
                if (accounts?.Contains(entry) != true) return;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path + ".tmp", bytes);
                    File.Move(path + ".tmp", path, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ModBase.Log(ex, "[Bedrock] 缓存 Xbox 头像失败", ModBase.LogLevel.Debug);
                }
                if (entry.AvatarUrl != url)
                {
                    entry.AvatarUrl = url;
                    Save();
                }
            }
            PublishAvatar(entry, image);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 下载 Xbox 头像失败", ModBase.LogLevel.Debug);
        }
        finally
        {
            BLoaderXUserBridge.Session? pending;
            lock (Sync)
            {
                entry.RetryAvatarAfter = DateTimeOffset.UtcNow.AddMinutes(1);
                entry.AvatarLoading = false;
                pending = entry.PendingAvatarRefresh;
                entry.PendingAvatarRefresh = null;
            }
            if (pending is not null) QueueAvatar(entry, pending, refresh: true);
        }
    }

    private static BitmapSource DecodeAvatar(Stream stream)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 128;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static bool PublishAvatar(Entry entry, BitmapSource image)
    {
        lock (Sync)
        {
            if (accounts?.Contains(entry) != true) return false;
            entry.Avatar = image;
        }
        AvatarChanged?.Invoke(entry);
        return true;
    }

    /// <summary>切换当前使用的账号；返回该账号可用的会话（必要时自动续期）。</summary>
    internal static async Task<BLoaderXUserBridge.Session> SetActiveAsync(string xuid,
        CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        lock (Sync)
        {
            var entry = accounts!.FirstOrDefault(x => x.Xuid == xuid)
                        ?? throw new InvalidOperationException("该基岩版账号已不存在，请重新添加。");
            activeXuid = entry.Xuid;
            Save();
        }

        return await EnsureActiveSessionAsync(cancellationToken);
    }

    internal static void Remove(string xuid)
    {
        EnsureLoaded();
        lock (Sync)
        {
            var entry = accounts!.FirstOrDefault(x => x.Xuid == xuid);
            accounts!.RemoveAll(x => x.Xuid == xuid);
            if (entry is not null && AvatarPath(entry) is { } path)
            {
                try
                {
                    File.Delete(path);
                    File.Delete(path + ".tmp");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ModBase.Log(ex, "[Bedrock] 清理 Xbox 头像缓存失败", ModBase.LogLevel.Debug);
                }
            }
            if (activeXuid == xuid)
                activeXuid = accounts.FirstOrDefault()?.Xuid;
            Save();
        }

        // 被删掉的正好是当前注入游戏的账号时，必须一起清掉内存会话，
        // 否则下一次启动仍会把已删除的账号喂给游戏。
        if (BLoaderXUserBridge.CurrentSession?.XblXuid == xuid)
            BLoaderXUserBridge.SetSession(null);
    }

    internal static void ForgetSession()
    {
        foreach (var entry in All)
        {
            entry.ProtectedSession = "";
            entry.SessionExpiresAt = 0;
        }

        lock (Sync) Save();
    }

    /// <summary>
    ///     取得当前选中账号的可用会话，依次尝试：
    ///     内存会话 → 磁盘缓存会话 → refresh_token 续期 → 用 SISU 中间凭证重签 XSTS。
    ///     没有任何账号时返回 null（此时按系统 Xbox 账号启动）。
    /// </summary>
    internal static async Task<BLoaderXUserBridge.Session?> EnsureActiveSessionAsync(
        CancellationToken cancellationToken = default)
    {
        var entry = Active;
        if (entry is null) return null;

        if (BLoaderXUserBridge.CurrentSession is { } live &&
            live.XblXuid == entry.Xuid && IsUsable(live))
        {
            QueueAvatar(entry, live);
            return live;
        }

        var cached = ReadCachedSession(entry);
        if (cached is not null && IsUsable(cached))
        {
            BLoaderXUserBridge.SetSession(cached);
            QueueAvatar(entry, cached);
            return cached;
        }

        // refresh_token 跨度最长，但它需要 offline_access，该客户端在授权阶段就会拒绝；
        // 只有令牌响应真的下发过才走这条。
        var refreshToken = EncryptHelper.SecretDecrypt(entry.ProtectedRefreshToken);
        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            var refreshed = await BLoaderXUserLogin.RefreshAsync(refreshToken, cancellationToken);
            QueueAvatar(SaveLogin(refreshed), refreshed.Session);
            return refreshed.Session;
        }

        // 用缓存的 SISU 票据重签 XSTS：不需要 MSA 令牌，也不需要用户再登录一次。
        var credential = ReadCredential(entry);
        if (credential is not null)
        {
            var renewed = await BLoaderXUserLogin.RenewXstsAsync(credential, cancellationToken);
            QueueAvatar(SaveLogin(renewed), renewed.Session);
            return renewed.Session;
        }

        throw new InvalidOperationException(
            $"账号 {entry.Gamertag} 的登录凭据已失效，请重新登录该账号。");
    }

    private static BLoaderXUserBridge.Session? ReadCachedSession(Entry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ProtectedSession)) return null;
        if (entry.SessionExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        try
        {
            var json = EncryptHelper.SecretDecrypt(entry.ProtectedSession);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<BLoaderXUserBridge.Session>(json);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "解析基岩版缓存会话失败，将重新续期", ModBase.LogLevel.Debug);
            return null;
        }
    }

    private static void CacheSession(Entry entry, BLoaderXUserBridge.Session session)
    {
        try
        {
            entry.ProtectedSession = EncryptHelper.SecretEncrypt(JsonSerializer.Serialize(session));
            entry.SessionExpiresAt = MinExpiry(session);
            var minutes = Math.Max(0, (entry.SessionExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) / 60);
            ModBase.Log($"[Bedrock] 已缓存账号 {session.XblGamertag} 的会话，有效期约 {minutes} 分钟",
                ModBase.LogLevel.Normal);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "缓存基岩版会话失败", ModBase.LogLevel.Debug);
            entry.ProtectedSession = "";
            entry.SessionExpiresAt = 0;
        }
    }

    private static bool IsUsable(BLoaderXUserBridge.Session session) =>
        MinExpiry(session) > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120;

    private static void CacheCredential(Entry entry, BLoaderXUserLogin.SisuCredential? credential)
    {
        if (credential is null) return;
        try
        {
            entry.ProtectedCredential = EncryptHelper.SecretEncrypt(JsonSerializer.Serialize(credential));
            entry.CredentialExpiresAt =
                long.TryParse(credential.ExpiresAt, out var expiry) ? expiry : 0;
            var minutes = Math.Max(0, (entry.CredentialExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) / 60);
            ModBase.Log($"[Bedrock] 已缓存账号 {credential.Gamertag} 的 SISU 凭证，可免登录续期约 {minutes} 分钟",
                ModBase.LogLevel.Normal);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "缓存基岩版 SISU 凭证失败", ModBase.LogLevel.Debug);
            entry.ProtectedCredential = "";
            entry.CredentialExpiresAt = 0;
        }
    }

    private static BLoaderXUserLogin.SisuCredential? ReadCredential(Entry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ProtectedCredential)) return null;
        // 留 2 分钟余量，避免拿到票据后刚发出去就过期
        if (entry.CredentialExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120) return null;
        try
        {
            var json = EncryptHelper.SecretDecrypt(entry.ProtectedCredential);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<BLoaderXUserLogin.SisuCredential>(json);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "解析基岩版 SISU 凭证失败，需要重新登录", ModBase.LogLevel.Debug);
            return null;
        }
    }

    /// <summary>会话里所有票据的最早过期时间，取最小值才不会用到已经过期的票据。</summary>
    private static long MinExpiry(BLoaderXUserBridge.Session session)
    {
        var values = new[]
        {
            session.XblTokenExpiryEpoch,
            session.SisuExpiryEpoch,
            session.MultiplayerExpiryEpoch,
            session.RealmsExpiryEpoch,
            session.LicensingExpiryEpoch
        };
        var min = long.MaxValue;
        foreach (var value in values)
        {
            if (!long.TryParse(value, out var parsed) || parsed <= 0) continue;
            if (parsed < min) min = parsed;
        }

        return min == long.MaxValue ? 0 : min;
    }
}
