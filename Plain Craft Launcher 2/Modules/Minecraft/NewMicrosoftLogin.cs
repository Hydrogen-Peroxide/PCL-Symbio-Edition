using PCL.Core.App;
using PCL.Core.IO.Net;
using PCL.Core.Minecraft.IdentityModel;

namespace PCL;

internal static class NewMicrosoftLogin
{
    public static async Task LoginAsync(CancellationTokenSource cancellation)
    {
        using var http = NetworkService.GetClient();
        http.Timeout = TimeSpan.FromSeconds(30);
        var login = new MicrosoftLoginClient(http);
        var result = await ModMain.frmMain!.Verification.RunAsync(false, cancellation,
            (show, token) => login.LoginAsync(Secrets.MSOAuthClientId, show, token));

        cancellation.Token.ThrowIfCancellationRequested();
        ModProfile.CommitMicrosoftProfile(result, select: true);
    }
}
