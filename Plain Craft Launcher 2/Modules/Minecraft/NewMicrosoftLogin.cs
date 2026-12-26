using PCL.Core.App;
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
        ModProfile.CommitMicrosoftProfile(result, select: true);
    }
}
