using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.IO.Net;
using PCL.Core.Minecraft.IdentityModel;

namespace PCL;

internal static class NewMicrosoftLogin
{
    public static async Task LoginAsync(CancellationToken cancellationToken = default)
    {
        using var http = NetworkService.GetClient();
        http.Timeout = TimeSpan.FromSeconds(30);
        var login = new MicrosoftLoginClient(http);
        var result = await login.LoginAsync(Secrets.MSOAuthClientId, (code, url) =>
        {
            ModBase.ClipboardSet(code);
            ModBase.OpenWebsite(url);
        }, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        ModProfile.selectedProfile = UpsertProfile(ModProfile.profileList, result);
        ModProfile.SaveProfile();
    }

    internal static ModProfile.McProfile UpsertProfile(List<ModProfile.McProfile> profiles, MicrosoftLoginResult result)
    {
        // 正版用户名可以变更，原地更新才能保留档案描述、头像选择和列表位置。
        var uuid = Guid.Parse(result.Uuid);
        var profile = profiles.FirstOrDefault(p => p.Type == ModLaunch.McLoginType.Ms &&
            Guid.TryParse(p.Uuid, out var existing) && existing == uuid);
        if (profile is null)
        {
            profile = new ModProfile.McProfile { Type = ModLaunch.McLoginType.Ms, Uuid = uuid.ToString("N") };
            profiles.Add(profile);
        }

        if (!string.IsNullOrWhiteSpace(result.Name)) profile.Username = result.Name;
        if (string.IsNullOrWhiteSpace(profile.Username))
            profile.Username = Lang.Text("Launch.Account.Microsoft.DefaultPlayer");
        profile.Name = profile.Username;
        profile.AccessToken = result.AccessToken;
        if (!string.IsNullOrWhiteSpace(result.RefreshToken)) profile.RefreshToken = result.RefreshToken;
        profile.ClientToken = profile.Uuid;
        profile.Expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        profile.RawJson = result.RawJson;
        return profile;
    }
}
