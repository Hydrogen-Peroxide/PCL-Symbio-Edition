using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PCL;

/// <summary>Loads the avatar images the shell and the account page show for Java profiles and Bedrock accounts.</summary>
internal static class SymbioAvatars
{
    private static readonly Dictionary<string, ImageSource?> BedrockCache = new();

    /// <summary>The cached skin head of a Java profile, if the launcher has already rendered it.</summary>
    public static ImageSource? Java(ModProfile.McProfile? profile)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.SkinHeadId)) return null;
        var file = Path.Combine(ModBase.pathTemp, "Cache", "Skin", "Head", profile.SkinHeadId + ".png");
        return File.Exists(file) ? Load(file) : null;
    }

    /// <summary>The Xbox game avatar for a Bedrock account, with the Windows picture as fallback.</summary>
    public static ImageSource? Bedrock(string? gamertag, string? avatarUrl = null)
    {
        if (string.IsNullOrWhiteSpace(gamertag) && string.IsNullOrWhiteSpace(avatarUrl)) return null;
        var cacheKey = $"{gamertag}|{avatarUrl}";
        if (BedrockCache.TryGetValue(cacheKey, out var cached)) return cached;
        var image = string.IsNullOrWhiteSpace(avatarUrl) ? null : Load(avatarUrl);
        if (image is null && !string.IsNullOrWhiteSpace(gamertag))
        {
            var path = ModBedrockAvatar.Resolve(gamertag);
            image = path is null ? null : Load(path);
        }

        BedrockCache[cacheKey] = image;
        return image;
    }

    public static ImageSource? Load(string source)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(source, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or ArgumentException or InvalidOperationException or System.Net.WebException)
        {
            return null;
        }
    }
}
